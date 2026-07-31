using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using NotificationService.Domain.Notifications;
using NotificationService.Domain.Preferences;

namespace NotificationService.Infrastructure.Persistence.Configurations;

internal sealed class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    public void Configure(EntityTypeBuilder<Notification> builder)
    {
        builder.ToTable("notifications");
        builder.HasKey(n => n.Id);

        builder.Property(n => n.Id).HasColumnName("id")
            .HasConversion(id => id.Value, value => new NotificationId(value)).HasColumnType("uuid");
        builder.Property(n => n.CustomerId).HasColumnName("customer_id")
            .HasConversion(id => id.Value, value => new CustomerId(value)).HasColumnType("uuid");

        builder.Property(n => n.Channel).HasColumnName("channel").HasConversion<int>();
        builder.Property(n => n.Type).HasColumnName("type").HasConversion<int>();
        builder.Property(n => n.Status).HasColumnName("status").HasConversion<int>();

        // The real address. Mapped from the private field so no caller can assign it directly.
        builder.Property<string>("_recipient").HasColumnName("recipient").HasMaxLength(320).IsRequired();

        builder.Property(n => n.TemplateKey).HasColumnName("template_key").HasMaxLength(100).IsRequired();
        builder.Property(n => n.Subject).HasColumnName("subject").HasMaxLength(200).IsRequired();
        builder.Property(n => n.Body).HasColumnName("body").HasMaxLength(2000).IsRequired();
        builder.Property(n => n.SourceEventId).HasColumnName("source_event_id");
        builder.Property(n => n.CorrelationId).HasColumnName("correlation_id").HasMaxLength(128).IsRequired();
        builder.Property(n => n.AttemptCount).HasColumnName("attempt_count");
        builder.Property(n => n.FailureCode).HasColumnName("failure_code").HasMaxLength(64);
        builder.Property(n => n.FailureReason).HasColumnName("failure_reason").HasMaxLength(500);
        builder.Property(n => n.SkipReason).HasColumnName("skip_reason").HasMaxLength(64);
        builder.Property(n => n.NextAttemptAtUtc).HasColumnName("next_attempt_at_utc");
        builder.Property(n => n.CreatedAtUtc).HasColumnName("created_at_utc");
        builder.Property(n => n.SentAtUtc).HasColumnName("sent_at_utc");
        builder.Property(n => n.FailedAtUtc).HasColumnName("failed_at_utc");

        builder.Ignore(n => n.Recipient);
        builder.Ignore(n => n.RecipientMasked);
        builder.Ignore(n => n.DomainEvents);

        // THE delivery-worker index. PARTIAL on status = 0 (Pending), so it holds only the small
        // set of undelivered rows: a table with millions of Sent notifications still gives the
        // worker an index range scan. Same trick as ix_outbox_pending.
        builder.HasIndex(n => n.NextAttemptAtUtc)
            .HasDatabaseName("ix_notifications_due")
            .HasFilter("status = 0");

        // Keyset pagination for GET /customers/{id}/notifications: matches ORDER BY exactly.
        builder.HasIndex(n => new { n.CustomerId, n.CreatedAtUtc, n.Id })
            .HasDatabaseName("ix_notifications_customer_created")
            .IsDescending(false, true, true);

        // Supports repeated-failure detection: (customer, type, created_at) range scan.
        builder.HasIndex(n => new { n.CustomerId, n.Type, n.CreatedAtUtc })
            .HasDatabaseName("ix_notifications_customer_type_created");

        // Lets an operator answer "what did this one request cause?" across every service.
        builder.HasIndex(n => n.CorrelationId).HasDatabaseName("ix_notifications_correlation");

        // Traces a notification back to the exact Kafka event that produced it.
        builder.HasIndex(n => n.SourceEventId).HasDatabaseName("ix_notifications_source_event");
    }
}

internal sealed class NotificationPreferencesConfiguration : IEntityTypeConfiguration<NotificationPreferences>
{
    public void Configure(EntityTypeBuilder<NotificationPreferences> builder)
    {
        builder.ToTable("notification_preferences");

        // One row per customer: the customer id IS the identity, not a foreign key.
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).HasColumnName("customer_id")
            .HasConversion(id => id.Value, value => new CustomerId(value)).HasColumnType("uuid");

        builder.Property(p => p.EnabledChannels).HasColumnName("enabled_channels").HasConversion<int>();

        // The subscription set is stored as a sorted CSV of enum names rather than a child table.
        // It is small, always read whole, never queried by element, and readable in psql during an
        // incident. A child table would add a join to the hottest read path for no benefit.
        // The declared type must match the BACKING FIELD's CLR type exactly (List<T>, not
        // IReadOnlyList<T>) - EF resolves the field by name and then type-checks it.
        builder.Property<List<NotificationType>>("_subscriptions")
            .HasColumnName("subscriptions")
            .HasMaxLength(400)
            .HasConversion(
                types => string.Join(',', types.Select(t => t.ToString()).OrderBy(n => n, StringComparer.Ordinal)),
                value => ParseSubscriptions(value),
                new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<List<NotificationType>>(
                    // Value comparer: without it EF compares the LIST BY REFERENCE and never
                    // detects that a customer changed their subscriptions.
                    (left, right) => left != null && right != null && left.SequenceEqual(right),
                    list => list.Aggregate(0, (hash, item) => HashCode.Combine(hash, item.GetHashCode())),
                    list => list.ToList()));

        builder.Property<decimal>("_lowBalanceThreshold")
            .HasColumnName("low_balance_threshold").HasColumnType("numeric(19,4)");
        builder.Property<string?>("_currencyCode")
            .HasColumnName("low_balance_currency").HasMaxLength(3).IsFixedLength();
        builder.Property<string>("_languageCode")
            .HasColumnName("language").HasMaxLength(8).IsRequired();
        builder.Property<string>("_timeZoneId")
            .HasColumnName("time_zone_id").HasMaxLength(64).IsRequired();

        // QuietHours is a struct with three fields; mapped as a complex-free trio of columns so a
        // psql query can read it without knowing about .NET value objects.
        builder.ComplexProperty(p => p.QuietHours, quiet =>
        {
            quiet.Property(q => q.IsEnabled).HasColumnName("quiet_hours_enabled");
            quiet.Property(q => q.Start).HasColumnName("quiet_hours_start");
            quiet.Property(q => q.End).HasColumnName("quiet_hours_end");
        });

        builder.Property(p => p.EmailAddress).HasColumnName("email_address").HasMaxLength(320);
        builder.Property(p => p.PhoneNumber).HasColumnName("phone_number").HasMaxLength(32);
        builder.Property(p => p.PushDeviceToken).HasColumnName("push_device_token").HasMaxLength(512);
        builder.Property(p => p.CreatedAtUtc).HasColumnName("created_at_utc");
        builder.Property(p => p.UpdatedAtUtc).HasColumnName("updated_at_utc");

        builder.Ignore(p => p.Subscriptions);
        builder.Ignore(p => p.LowBalanceThreshold);
        builder.Ignore(p => p.PreferredLanguage);
        builder.Ignore(p => p.TimeZoneId);
        builder.Ignore(p => p.DomainEvents);
    }

    private static List<NotificationType> ParseSubscriptions(string value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                   .Select(name => Enum.TryParse<NotificationType>(name, out var type)
                       ? (NotificationType?)type
                       : null)
                   // An unknown name means the row was written by a NEWER version of the service.
                   // Dropping it is the right call: this build cannot render that type anyway, and
                   // crashing on read would take the service down during a rolling deploy.
                   .Where(type => type.HasValue)
                   .Select(type => type!.Value)
                   .ToList();
}

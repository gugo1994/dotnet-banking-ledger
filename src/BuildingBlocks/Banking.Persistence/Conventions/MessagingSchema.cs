using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Banking.Persistence;

/// <summary>Table names shared between the EF mappings and the raw SQL in the outbox worker.</summary>
public static class MessagingTables
{
    public const string Outbox = "outbox_messages";
    public const string Inbox = "inbox_messages";
    public const string Idempotency = "idempotency_records";
}

/// <summary>
/// EF Core mappings for the three messaging tables, reused by every service's DbContext.
/// </summary>
public static class MessagingSchema
{
    /// <summary>Call from <c>OnModelCreating</c> to add outbox, inbox and idempotency tables.</summary>
    public static ModelBuilder AddMessagingTables(this ModelBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Entity<OutboxMessage>(ConfigureOutbox);
        builder.Entity<InboxMessage>(ConfigureInbox);
        builder.Entity<IdempotencyRecord>(ConfigureIdempotency);
        return builder;
    }

    private static void ConfigureOutbox(EntityTypeBuilder<OutboxMessage> entity)
    {
        entity.ToTable(MessagingTables.Outbox);
        entity.HasKey(x => x.Id);

        entity.Property(x => x.Id).HasColumnName("id");
        entity.Property(x => x.EventId).HasColumnName("event_id");
        entity.Property(x => x.EventType).HasColumnName("event_type").HasMaxLength(200).IsRequired();
        entity.Property(x => x.EventVersion).HasColumnName("event_version");
        entity.Property(x => x.Topic).HasColumnName("topic").HasMaxLength(200).IsRequired();
        entity.Property(x => x.AggregateId).HasColumnName("aggregate_id").HasMaxLength(100).IsRequired();
        entity.Property(x => x.PayloadJson).HasColumnName("payload").HasColumnType("jsonb").IsRequired();
        entity.Property(x => x.HeadersJson).HasColumnName("headers").HasColumnType("jsonb").IsRequired();
        entity.Property(x => x.CorrelationId).HasColumnName("correlation_id").HasMaxLength(128).IsRequired();
        entity.Property(x => x.CausationId).HasColumnName("causation_id").HasMaxLength(128);
        entity.Property(x => x.OccurredAtUtc).HasColumnName("occurred_at_utc");
        entity.Property(x => x.Status).HasColumnName("status").HasConversion<int>();
        entity.Property(x => x.PublishedAtUtc).HasColumnName("published_at_utc");
        entity.Property(x => x.RetryCount).HasColumnName("retry_count");
        entity.Property(x => x.NextAttemptAtUtc).HasColumnName("next_attempt_at_utc");
        entity.Property(x => x.LastError).HasColumnName("last_error").HasMaxLength(1000);
        entity.Property(x => x.ClaimedBy).HasColumnName("claimed_by").HasMaxLength(128);
        entity.Property(x => x.ClaimedAtUtc).HasColumnName("claimed_at_utc");
        entity.Property(x => x.KafkaPartition).HasColumnName("kafka_partition");
        entity.Property(x => x.KafkaOffset).HasColumnName("kafka_offset");

        // The event id is globally unique: a PARTIAL unique index would be cheaper but this one
        // also stops a handler accidentally enqueuing the same event id twice.
        entity.HasIndex(x => x.EventId).IsUnique().HasDatabaseName("ux_outbox_event_id");

        // THE hot-path index. PARTIAL (WHERE status = 0) so it only contains the small working
        // set of undelivered rows: a table with 50M published rows still has a tiny index here,
        // and the worker's claim query is an index range scan regardless of history size.
        entity.HasIndex(x => new { x.NextAttemptAtUtc, x.OccurredAtUtc })
            .HasDatabaseName("ix_outbox_pending")
            .HasFilter("status = 0");

        // Supports the retention/cleanup job and the "stuck in flight" alert query.
        entity.HasIndex(x => new { x.Status, x.PublishedAtUtc }).HasDatabaseName("ix_outbox_status_published");
    }

    private static void ConfigureInbox(EntityTypeBuilder<InboxMessage> entity)
    {
        entity.ToTable(MessagingTables.Inbox);

        // Composite key: the same event must be processable once per consumer group.
        entity.HasKey(x => new { x.ConsumerName, x.EventId });

        entity.Property(x => x.ConsumerName).HasColumnName("consumer_name").HasMaxLength(128);
        entity.Property(x => x.EventId).HasColumnName("event_id");
        entity.Property(x => x.EventType).HasColumnName("event_type").HasMaxLength(200).IsRequired();
        entity.Property(x => x.ProcessedAtUtc).HasColumnName("processed_at_utc");
        entity.Property(x => x.Result).HasColumnName("result").HasConversion<int>();
        entity.Property(x => x.Notes).HasColumnName("notes").HasMaxLength(500);

        entity.HasIndex(x => x.ProcessedAtUtc).HasDatabaseName("ix_inbox_processed_at");
    }

    private static void ConfigureIdempotency(EntityTypeBuilder<IdempotencyRecord> entity)
    {
        entity.ToTable(MessagingTables.Idempotency);
        entity.HasKey(x => x.Id);

        entity.Property(x => x.Id).HasColumnName("id");
        entity.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(128).IsRequired();
        entity.Property(x => x.Endpoint).HasColumnName("endpoint").HasMaxLength(256).IsRequired();
        entity.Property(x => x.RequestHash).HasColumnName("request_hash").HasMaxLength(64).IsRequired();
        entity.Property(x => x.CorrelationId).HasColumnName("correlation_id").HasMaxLength(128).IsRequired();
        entity.Property(x => x.Status).HasColumnName("status").HasConversion<int>();
        entity.Property(x => x.ResponseStatusCode).HasColumnName("response_status_code");
        entity.Property(x => x.ResponseBody).HasColumnName("response_body").HasColumnType("jsonb");
        entity.Property(x => x.ResourceId).HasColumnName("resource_id");
        entity.Property(x => x.CreatedAtUtc).HasColumnName("created_at_utc");
        entity.Property(x => x.CompletedAtUtc).HasColumnName("completed_at_utc");
        entity.Property(x => x.ExpiresAtUtc).HasColumnName("expires_at_utc");

        // THE constraint that makes idempotency correct. Not application logic - the database.
        // Two concurrent identical requests both INSERT; exactly one survives.
        entity.HasIndex(x => new { x.Endpoint, x.IdempotencyKey })
            .IsUnique()
            .HasDatabaseName("ux_idempotency_endpoint_key");

        entity.HasIndex(x => x.ExpiresAtUtc).HasDatabaseName("ix_idempotency_expires");
    }

}

/// <summary>
/// Marks a DbContext that carries the messaging tables, so the shared workers can be generic.
/// </summary>
public interface IMessagingDbContext
{
    DbSet<OutboxMessage> OutboxMessages { get; }

    DbSet<InboxMessage> InboxMessages { get; }

    DbSet<IdempotencyRecord> IdempotencyRecords { get; }
}

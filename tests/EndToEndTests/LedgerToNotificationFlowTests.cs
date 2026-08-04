using System.Net.Http.Json;
using System.Text.Json;
using Banking.EventContracts;
using Banking.Kafka;
using Confluent.Kafka;
using Xunit;

namespace EndToEndTests;

/// <summary>
/// Drives the REAL cross-service path: a withdrawal posted through the ledger's HTTP API must end
/// up as a stored, delivered notification in a different service's database.
/// </summary>
/// <remarks>
/// <para>This is the only test in the suite that proves the SEAMS: outbox publication, topic
/// naming, envelope compatibility, payload field names, inbox deduplication and delivery. Unit and
/// integration tests each verify one side of those seams; only this one verifies they agree.</para>
///
/// <para><b>It requires both services to be running</b>, because that is what it is testing.
/// Rather than fail on a developer machine where they are not, it SKIPS with an explicit reason -
/// a red test that only means "you didn't start the stack" trains people to ignore red tests.
/// Start them with <c>./scripts/run-local.sh</c> and re-run.</para>
/// </remarks>
public sealed class LedgerToNotificationFlowTests
{
    private const string LedgerBaseUrl = "http://localhost:8083";
    private const string NotificationBaseUrl = "http://localhost:8084";
    private const string KafkaBootstrap = "localhost:29092";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static async Task<bool> IsUpAsync(string baseUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var response = await client.GetAsync(new Uri($"{baseUrl}/health/ready"), cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    [Fact]
    public async Task A_withdrawal_in_the_ledger_becomes_a_delivered_notification()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        Assert.SkipUnless(
            await IsUpAsync(LedgerBaseUrl, cancellationToken) &&
            await IsUpAsync(NotificationBaseUrl, cancellationToken),
            "Requires the ledger (8083) and notification (8084) services plus Postgres and Kafka. " +
            "Start them with ./scripts/run-local.sh, then re-run.");

        var customerId = Guid.NewGuid();
        var token = DevToken.Mint(customerId);

        using var ledger = new HttpClient { BaseAddress = new Uri(LedgerBaseUrl) };
        using var notifications = new HttpClient { BaseAddress = new Uri(NotificationBaseUrl) };
        ledger.DefaultRequestHeaders.Authorization = new("Bearer", token);
        notifications.DefaultRequestHeaders.Authorization = new("Bearer", token);

        // ---- 1. the customer configures how they want to be told -------------------------
        var preferencesResponse = await notifications.PutAsJsonAsync(
            $"/api/v1/customers/{customerId}/notification-preferences",
            new
            {
                enabledChannels = new[] { "Email", "Sms" },
                subscribedTypes = new[] { "DepositCompleted", "WithdrawalCompleted" },
                preferredLanguage = "en",
                timeZoneId = "UTC",
                emailAddress = "e2e@bank.local",
                phoneNumber = "+37491000001",
            },
            Json, cancellationToken);
        preferencesResponse.EnsureSuccessStatusCode();

        // ---- 2. the ledger learns about the customer (normally via bank.customer.created) --
        await SeedLedgerCustomerAsync(customerId, cancellationToken);

        // ---- 3. money moves through the ledger's public API -------------------------------
        var account = await PostAsync(ledger, "/api/v1/accounts",
            new { customerId, currency = "USD" }, cancellationToken);
        var accountId = account.GetProperty("accountId").GetString()!;

        await PostAsync(ledger, $"/api/v1/accounts/{accountId}/deposits",
            new { amount = 900.00m, currency = "USD" }, cancellationToken);
        var withdrawal = await PostAsync(ledger, $"/api/v1/accounts/{accountId}/withdrawals",
            new { amount = 125.00m, currency = "USD" }, cancellationToken);

        Assert.Equal("Completed", withdrawal.GetProperty("status").GetString());
        var correlationHint = withdrawal.GetProperty("correlationId").GetString()!;

        // ---- 4. ledger outbox -> Kafka -> notification consumer -> delivery ---------------
        var delivered = await WaitForAsync(async () =>
        {
            var page = await notifications.GetFromJsonAsync<JsonElement>(
                $"/api/v1/customers/{customerId}/notifications?pageSize=50", Json, cancellationToken);

            var items = page.GetProperty("items").EnumerateArray()
                .Where(i => i.GetProperty("type").GetString() == "WithdrawalCompleted"
                         && i.GetProperty("status").GetString() == "Sent")
                .ToList();

            return items.Count == 2 ? items : null;   // one per enabled channel
        }, TimeSpan.FromSeconds(45), cancellationToken);

        Assert.NotNull(delivered);
        Assert.Equal(2, delivered.Count);

        // ---- 5. the assertions that matter ------------------------------------------------
        foreach (var notification in delivered)
        {
            var channel = notification.GetProperty("channel").GetString();
            var body = notification.GetProperty("body").GetString()!;
            var recipient = notification.GetProperty("recipientMasked").GetString()!;

            // The amount reached the customer intact...
            Assert.Contains("125.00 USD", body, StringComparison.Ordinal);

            // ...the account number did NOT arrive unmasked...
            Assert.Contains("****", body, StringComparison.Ordinal);
            Assert.DoesNotContain("AM82BANK", body, StringComparison.OrdinalIgnoreCase);

            // ...and the recipient is masked even for the customer's own history.
            Assert.DoesNotContain("e2e@bank.local", recipient, StringComparison.Ordinal);
            Assert.DoesNotContain("+37491000001", recipient, StringComparison.Ordinal);

            // The correlation id survived HTTP -> outbox -> Kafka -> consumer -> notification.
            Assert.Equal(correlationHint, notification.GetProperty("correlationId").GetString());

            if (channel == "Sms")
            {
                Assert.True(body.Length <= 160, $"SMS body was {body.Length} characters");
            }
        }

        // ---- 6. the notification service published its own outcome events -----------------
        var sentEvents = ReadTopic(Topics.NotificationSent, TimeSpan.FromSeconds(15))
            .Where(e => e.RootElement.GetProperty("payload").GetProperty("customerId").GetString() == customerId.ToString())
            .ToList();

        Assert.NotEmpty(sentEvents);
        foreach (var document in sentEvents)
        {
            var payload = document.RootElement.GetProperty("payload");
            // Even on the wire, only the masked recipient travels.
            Assert.DoesNotContain("e2e@bank.local",
                payload.GetProperty("recipientMasked").GetString()!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_financial_request_without_an_idempotency_key_is_told_why()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        Assert.SkipUnless(
            await IsUpAsync(LedgerBaseUrl, cancellationToken),
            "Requires the ledger service on 8083. Start it with ./scripts/run-local.sh.");

        // REGRESSION. Controllers used to bind the header as a required `string`, so MVC model
        // binding rejected a missing header with a generic "The idempotencyKey field is required"
        // BEFORE IdempotencyFilter ran - making the filter's actual explanation dead code.
        // The binding is now `string?` so the filter owns the rule and this message is reachable.
        var customerId = Guid.NewGuid();
        using var ledger = new HttpClient { BaseAddress = new Uri(LedgerBaseUrl) };
        ledger.DefaultRequestHeaders.Authorization = new("Bearer", DevToken.Mint(customerId));

        using var content = JsonContent.Create(new { amount = 10.00m, currency = "USD" }, options: Json);
        var response = await ledger.PostAsync(
            new Uri($"/api/v1/accounts/{Guid.NewGuid()}/deposits", UriKind.Relative), content, cancellationToken);

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);

        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken)).RootElement;
        Assert.Equal("missing_idempotency_key", problem.GetProperty("errorCode").GetString());

        // The point of the fix: the message explains what the header is FOR.
        var detail = problem.GetProperty("detail").GetString()!;
        Assert.Contains("Idempotency-Key", detail, StringComparison.Ordinal);
        Assert.Contains("UUID", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_openapi_document_reports_the_idempotency_header_as_required()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        Assert.SkipUnless(
            await IsUpAsync(LedgerBaseUrl, cancellationToken),
            "Requires the ledger service on 8083. Start it with ./scripts/run-local.sh.");

        // The binding is optional so the filter can own the rule; without the OpenAPI transformer
        // the published contract would advertise the header as optional, which is the opposite of
        // what the server enforces.
        using var client = new HttpClient { BaseAddress = new Uri(LedgerBaseUrl) };
        var document = await client.GetFromJsonAsync<JsonElement>(
            "/openapi/v1.json", Json, cancellationToken);

        var parameters = document
            .GetProperty("paths")
            .GetProperty("/api/v1/accounts/{accountId}/withdrawals")
            .GetProperty("post")
            .GetProperty("parameters")
            .EnumerateArray()
            .ToList();

        var header = Assert.Single(parameters, p =>
            p.GetProperty("name").GetString() == "Idempotency-Key");

        Assert.True(header.GetProperty("required").GetBoolean());
    }

    private static async Task<JsonElement> PostAsync(
        HttpClient client, string path, object body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, options: Json),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

        var response = await client.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"POST {path} failed: {(int)response.StatusCode} {content}");

        return JsonDocument.Parse(content).RootElement.Clone();
    }

    /// <summary>
    /// Writes the ledger's local customer projection directly.
    /// </summary>
    /// <remarks>
    /// In the finished system this row is written by the ledger's <c>bank.customer.created.v1</c>
    /// consumer. CustomerService is not implemented yet (see docs/STATUS.md), so the test seeds
    /// what that consumer would have produced. Everything downstream is exercised for real.
    /// </remarks>
    private static async Task SeedLedgerCustomerAsync(Guid customerId, CancellationToken cancellationToken)
    {
        await using var connection = new Npgsql.NpgsqlConnection(
            "Host=localhost;Port=55432;Database=banking_ledger;Username=ledger_svc;Password=dev_ledger_pwd");
        await connection.OpenAsync(cancellationToken);

        await using var command = new Npgsql.NpgsqlCommand(
            "INSERT INTO customer_snapshots (customer_id, status, updated_at_utc) " +
            "VALUES (@id, 'Active', now()) ON CONFLICT DO NOTHING", connection);
        command.Parameters.AddWithValue("id", customerId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<T?> WaitForAsync<T>(
        Func<Task<T?>> probe, TimeSpan timeout, CancellationToken cancellationToken)
        where T : class
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (DateTime.UtcNow < deadline)
        {
            var result = await probe();
            if (result is not null)
            {
                return result;
            }

            await Task.Delay(500, cancellationToken);
        }

        return null;
    }

    private static List<JsonDocument> ReadTopic(string topic, TimeSpan timeout)
    {
        var config = new ConsumerConfig
        {
            BootstrapServers = KafkaBootstrap,
            // A throwaway group so the assertion always reads from the beginning and never
            // disturbs the real service's committed offsets.
            GroupId = $"e2e-assert-{Guid.NewGuid():N}",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
        };

        using var consumer = new ConsumerBuilder<string, string>(config).Build();
        consumer.Subscribe(topic);

        var documents = new List<JsonDocument>();
        var deadline = DateTime.UtcNow.Add(timeout);

        while (DateTime.UtcNow < deadline)
        {
            var result = consumer.Consume(TimeSpan.FromMilliseconds(500));
            if (result?.Message is null)
            {
                if (documents.Count > 0)
                {
                    break;   // drained
                }

                continue;
            }

            documents.Add(JsonDocument.Parse(result.Message.Value));
        }

        consumer.Close();
        return documents;
    }
}

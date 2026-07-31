using Xunit;

namespace EndToEndTests;

/// <summary>
/// Cross-service end-to-end scenarios.
/// </summary>
/// <remarks>
/// <para>The full scenario — register a customer, authenticate, open two accounts, deposit,
/// transfer, withdraw, then assert balances, ledger entries, notification records and audit
/// records — spans IdentityService, CustomerService, NotificationService and AuditService.
/// Those services are scaffolded but not yet implemented (see docs/STATUS.md), so writing the
/// assertions now would produce a test that cannot pass and tells nobody anything.</para>
///
/// <para>The single-service equivalents of every step DO exist and DO run today:</para>
/// <list type="bullet">
/// <item><c>scripts/demo.sh</c> — the whole money flow against the running service, including the
/// duplicate-idempotency-key replay and the concurrent-withdrawal check.</item>
/// <item><c>IntegrationTests.LedgerPersistenceTests</c> — the same guarantees as automated tests
/// against a real PostgreSQL.</item>
/// </list>
/// </remarks>
public sealed class CrossServiceScenarioTests
{
    [Fact]
    public void Full_cross_service_journey_is_pending_the_remaining_services()
    {
        Assert.Skip(
            "Requires IdentityService, CustomerService, NotificationService and AuditService. " +
            "See docs/STATUS.md. Run scripts/demo.sh for the implemented single-service flow.");
    }
}

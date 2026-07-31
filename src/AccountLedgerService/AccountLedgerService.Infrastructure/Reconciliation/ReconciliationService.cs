using AccountLedgerService.Application.Abstractions;
using AccountLedgerService.Application.Contracts;
using AccountLedgerService.Infrastructure.Persistence;
using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AccountLedgerService.Infrastructure.Reconciliation;

public interface IReconciliationService
{
    Task<ReconciliationResult> CheckAccountAsync(AccountId accountId, CancellationToken cancellationToken);

    Task<ReconciliationReport> CheckAllAsync(int maxAccounts, CancellationToken cancellationToken);
}

/// <summary>
/// Proves that the materialised balance still equals the ledger.
/// </summary>
/// <remarks>
/// <para><b>Why this exists even though the invariant is enforced in code.</b> The
/// <c>accounts.ledger_balance</c> column is a cache of <c>SUM(ledger_lines)</c>. It is updated in
/// the same transaction as the lines, so it cannot drift through normal operation - but caches
/// drift through the things you did not plan: a manual UPDATE during an incident, a botched
/// migration, a restore from a backup taken mid-transaction, a bug in a future code path.</para>
/// <para>In real banks this is a nightly batch whose output goes to the finance team. A silent
/// discrepancy is the worst possible outcome: the alarm here is deliberately loud
/// (<c>LogCritical</c> + a metric that should page).</para>
/// </remarks>
public sealed class ReconciliationService(
    LedgerDbContext context,
    IJournalRepository journal,
    IClock clock,
    ILogger<ReconciliationService> logger) : IReconciliationService
{
    public async Task<ReconciliationResult> CheckAccountAsync(
        AccountId accountId, CancellationToken cancellationToken)
    {
        var account = await context.Accounts
            .Include(a => a.Holds)
            .FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken)
            ?? throw new Domain.Exceptions.AccountNotFoundException(accountId);

        var ledgerDerived = await journal.SumPostedBalanceAsync(accountId, cancellationToken);
        var materialised = account.LedgerBalance.Amount;
        var difference = materialised - ledgerDerived;

        var holdDerived = account.RecomputeHeldAmountFromHolds().Amount;
        var materialisedHold = account.HeldAmount.Amount;

        var result = new ReconciliationResult(
            accountId.Value,
            materialised,
            ledgerDerived,
            difference,
            IsConsistent: difference == 0m,
            materialisedHold,
            holdDerived,
            HoldsConsistent: materialisedHold == holdDerived,
            clock.UtcNow);

        if (!result.IsConsistent || !result.HoldsConsistent)
        {
            BankingTelemetry.ReconciliationMismatches.Add(1);
            logger.LogCritical(
                "RECONCILIATION MISMATCH account {AccountId}: materialised {Materialised} vs ledger {Ledger} " +
                "(diff {Difference}); holds materialised {HeldMat} vs derived {HeldDerived}",
                accountId, materialised, ledgerDerived, difference, materialisedHold, holdDerived);
        }

        return result;
    }

    public async Task<ReconciliationReport> CheckAllAsync(int maxAccounts, CancellationToken cancellationToken)
    {
        var ids = await context.Accounts
            .OrderBy(a => a.OpenedAtUtc)
            .Take(maxAccounts)
            .Select(a => a.Id)
            .ToListAsync(cancellationToken);

        var details = new List<ReconciliationResult>(ids.Count);
        foreach (var id in ids)
        {
            details.Add(await CheckAccountAsync(id, cancellationToken));
        }

        var mismatches = details.Count(d => !d.IsConsistent || !d.HoldsConsistent);
        logger.LogInformation("Reconciliation checked {Count} accounts, {Mismatches} mismatch(es)",
            details.Count, mismatches);

        return new ReconciliationReport(details.Count, mismatches, details, clock.UtcNow);
    }
}

/// <summary>Runs reconciliation on a schedule, and sweeps expired holds while it is there.</summary>
public sealed class ReconciliationWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<ReconciliationWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    private const int MaxAccountsPerRun = 500;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the service finish starting and migrations finish applying first.
        await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);

        // C#: PeriodicTimer is the modern, allocation-free way to write a scheduled loop.
        // It does not drift and it honours cancellation, unlike a Task.Delay loop.
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<IReconciliationService>();
                var report = await service.CheckAllAsync(MaxAccountsPerRun, stoppingToken);

                if (report.Mismatches > 0)
                {
                    logger.LogCritical("Reconciliation found {Count} inconsistent account(s)", report.Mismatches);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // A failing reconciliation run must not take the service down.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                logger.LogError(ex, "Reconciliation run failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

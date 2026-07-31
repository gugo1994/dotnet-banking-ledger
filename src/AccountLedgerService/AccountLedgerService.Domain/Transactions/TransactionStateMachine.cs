using AccountLedgerService.Domain.Exceptions;
using Banking.SharedKernel;

namespace AccountLedgerService.Domain.Transactions;

/// <summary>
/// The single source of truth for which transaction status changes are legal.
/// </summary>
/// <remarks>
/// <para>Why an explicit machine rather than <c>if</c>s scattered across handlers: every illegal
/// edge is a way to double-spend or to lose an audit trail. Having them in one table means the
/// unit test <c>TransactionStateMachineTests</c> can assert the entire graph, and a reviewer can
/// read the rules in ten seconds.</para>
///
/// <code>
///   Pending    -> Processing | Failed | Cancelled
///   Processing -> Completed  | Failed
///   Completed  -> Reversed                  (compensating entry, never an edit)
///   Failed     -> (terminal)
///   Reversed   -> (terminal)
///   Cancelled  -> (terminal)
/// </code>
///
/// <para>Notable *absent* edges and why:</para>
/// <list type="bullet">
/// <item><c>Completed -&gt; Failed</c>: money already moved. The only way back is a reversal,
/// which is itself a new transaction with its own id and its own ledger entry.</item>
/// <item><c>Failed -&gt; Pending</c> (retry): a retry is a NEW transaction. Reusing the id would
/// make "how many times did we try" unanswerable and break idempotency bookkeeping.</item>
/// <item><c>Processing -&gt; Cancelled</c>: once postings have started, the outcome is decided by
/// the database transaction - it either commits (Completed) or rolls back (Failed).</item>
/// </list>
/// </remarks>
public static class TransactionStateMachine
{
    private static readonly Dictionary<TransactionStatus, TransactionStatus[]> Allowed = new()
    {
        [TransactionStatus.Pending] =
        [
            TransactionStatus.Processing,
            TransactionStatus.Failed,
            TransactionStatus.Cancelled,
        ],
        [TransactionStatus.Processing] =
        [
            TransactionStatus.Completed,
            TransactionStatus.Failed,
        ],
        [TransactionStatus.Completed] =
        [
            TransactionStatus.Reversed,
        ],
        [TransactionStatus.Failed] = [],
        [TransactionStatus.Reversed] = [],
        [TransactionStatus.Cancelled] = [],
    };

    public static IReadOnlyDictionary<TransactionStatus, TransactionStatus[]> Transitions => Allowed;

    public static bool IsTerminal(TransactionStatus status) => Allowed[status].Length == 0;

    public static bool CanTransition(TransactionStatus from, TransactionStatus to) =>
        Allowed.TryGetValue(from, out var targets) && Array.IndexOf(targets, to) >= 0;

    public static void EnsureCanTransition(TransactionId id, TransactionStatus from, TransactionStatus to)
    {
        if (!CanTransition(from, to))
        {
            throw new InvalidTransactionStateException(id, from.ToString(), to.ToString());
        }
    }
}

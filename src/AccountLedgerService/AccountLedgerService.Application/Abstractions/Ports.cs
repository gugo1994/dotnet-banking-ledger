using AccountLedgerService.Domain.Accounts;
using AccountLedgerService.Domain.Ledger;
using AccountLedgerService.Domain.Transactions;
using Banking.SharedKernel;

namespace AccountLedgerService.Application.Abstractions;

/// <summary>
/// Account persistence.
/// </summary>
/// <remarks>
/// <para><b>Why this is not <c>IRepository&lt;T&gt;</c>.</b> A generic repository would have to
/// expose <c>IQueryable</c> to be useful, at which point it hides nothing and adds a layer; or it
/// exposes only <c>GetById</c>, at which point <see cref="GetForUpdateAsync"/> - the single most
/// important method in this service - has nowhere to live. Locking semantics are a first-class
/// part of the contract here, so the interface names them explicitly (ADR-0013).</para>
/// </remarks>
public interface IAccountRepository
{
    /// <summary>Reads an account WITHOUT locking. For queries only - never before a debit.</summary>
    Task<BankAccount?> FindAsync(AccountId accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Reads an account and holds a row lock until the transaction ends (<c>SELECT ... FOR UPDATE</c>).
    /// </summary>
    /// <remarks>
    /// <para>This is what makes concurrent withdrawals correct. Read Committed - PostgreSQL's
    /// default - lets two transactions both read balance 100, both decide 80 is affordable, and
    /// both write 20. The account ends at 20 having paid out 160. <c>FOR UPDATE</c> serialises
    /// them: the second blocks until the first commits, then re-reads 20 and correctly refuses.</para>
    /// <para>Optimistic concurrency (the xmin token) would also catch it, but by failing the
    /// second request. Under ATM-style contention, blocking briefly and succeeding is better UX
    /// than a 409 the client has to retry. Both mechanisms are active; see docs/09-concurrency.md.</para>
    /// </remarks>
    Task<BankAccount?> GetForUpdateAsync(AccountId accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Locks SEVERAL accounts in a deterministic order.
    /// </summary>
    /// <remarks>
    /// A transfer locks two rows. If request A locks X then Y while request B locks Y then X, the
    /// two deadlock. Sorting the ids before locking makes every transaction acquire locks in the
    /// same global order, which makes that deadlock impossible rather than merely unlikely.
    /// </remarks>
    Task<IReadOnlyList<BankAccount>> GetForUpdateAsync(
        IReadOnlyCollection<AccountId> accountIds, CancellationToken cancellationToken);

    Task<BankAccount?> FindByAccountNumberAsync(string accountNumber, CancellationToken cancellationToken);

    Task<IReadOnlyList<BankAccount>> ListByCustomerAsync(CustomerId customerId, CancellationToken cancellationToken);

    void Add(BankAccount account);

    /// <summary>Next value of the account-number sequence. Backed by a PostgreSQL SEQUENCE.</summary>
    Task<long> NextAccountSerialAsync(CancellationToken cancellationToken);
}

public interface IJournalRepository
{
    void Add(JournalEntry entry);

    Task<JournalEntry?> FindAsync(JournalEntryId id, CancellationToken cancellationToken);

    /// <summary>Sums the ledger lines for an account. The reconciliation source of truth.</summary>
    Task<decimal> SumPostedBalanceAsync(AccountId accountId, CancellationToken cancellationToken);
}

public interface ITransactionRepository
{
    void Add(FinancialTransaction transaction);

    Task<FinancialTransaction?> FindAsync(TransactionId id, CancellationToken cancellationToken);

    Task<FinancialTransaction?> FindByIdempotencyKeyAsync(string key, CancellationToken cancellationToken);

    /// <summary>Keyset-paginated statement lines for an account.</summary>
    Task<Page<FinancialTransaction>> ListForAccountAsync(
        AccountId accountId, PageRequest page, CancellationToken cancellationToken);
}

/// <summary>
/// Transaction boundary control.
/// </summary>
/// <remarks>
/// Explicit rather than implicit: a handler that moves money must be able to say exactly where its
/// transaction starts and ends. "SaveChanges opens its own transaction" is fine for one aggregate
/// and completely inadequate when a transfer has to update two accounts, insert a journal entry,
/// insert a transaction row and insert an outbox row atomically.
/// </remarks>
public interface IUnitOfWork
{
    Task<IAsyncDisposable> BeginTransactionAsync(CancellationToken cancellationToken);

    Task SaveChangesAsync(CancellationToken cancellationToken);

    Task CommitAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Converts the domain events raised by an aggregate into outbox rows.
/// </summary>
/// <remarks>
/// Called inside the business transaction, before <c>SaveChangesAsync</c>. That is what makes the
/// event and the balance change atomic. The implementation lives in Infrastructure because it
/// needs the DbContext; the Application layer only knows this shape.
/// </remarks>
public interface IDomainEventDispatcher
{
    void Dispatch(IEnumerable<IDomainEvent> domainEvents, string correlationId);
}

/// <summary>
/// Local read model of customers, kept up to date by the customer-created consumer.
/// </summary>
/// <remarks>
/// <b>Why not an HTTP call to CustomerService.</b> Opening an account would then fail whenever the
/// customer service is down, and would add its latency to every request. Because account opening
/// only needs "does this customer exist and is it active", the ledger keeps its own tiny copy,
/// updated asynchronously. That is eventual consistency used deliberately: the cost is that an
/// account cannot be opened in the few hundred milliseconds before the CustomerCreated event
/// arrives, which is an acceptable trade for removing a hard runtime dependency.
/// </remarks>
public interface ICustomerDirectory
{
    Task<bool> ExistsAndIsActiveAsync(CustomerId customerId, CancellationToken cancellationToken);

    Task UpsertAsync(CustomerId customerId, string status, DateTime updatedAtUtc, CancellationToken cancellationToken);
}

/// <summary>
/// Re-runs a unit of work when PostgreSQL aborts it for a transient reason.
/// </summary>
/// <remarks>
/// An Application-layer PORT, not the concrete <c>Banking.Persistence.TransactionRetryPolicy</c>.
/// Handlers must not know that "transient" means SQLSTATE 40001/40P01 - that is a PostgreSQL
/// detail, and referencing the persistence assembly from here would invert the dependency rule
/// that the architecture tests enforce.
/// </remarks>
public interface ITransactionRetryPolicy
{
    Task<T> ExecuteAsync<T>(
        string operationName, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken);
}

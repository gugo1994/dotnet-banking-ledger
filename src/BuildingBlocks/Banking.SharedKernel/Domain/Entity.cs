namespace Banking.SharedKernel;

/// <summary>
/// Base class for entities: objects whose identity, not their attribute values, defines equality.
/// </summary>
/// <remarks>
/// <para>CLASS vs RECORD, the decision that trips up most people coming from Node/TypeScript:
/// an <b>entity</b> is a class because it has a lifecycle and mutable state, and two accounts with
/// identical balances are still different accounts. A <b>value object</b> (Money, Currency) is a
/// record/record struct because it has no identity and is compared field by field.
/// Using a <c>record</c> for an entity would generate value-based equality, which is wrong and
/// silently breaks EF Core change tracking and collection semantics.</para>
///
/// <para>The generic parameter keeps the id strongly typed so <c>Entity&lt;AccountId&gt;</c> and
/// <c>Entity&lt;CustomerId&gt;</c> are unrelated types.</para>
/// </remarks>
/// <typeparam name="TId">A strongly typed identifier, e.g. <see cref="AccountId"/>.</typeparam>
public abstract class Entity<TId>
    where TId : struct, IStronglyTypedId
{
    protected Entity(TId id) => Id = id;

    /// <summary>EF Core materialisation constructor. Never call from domain code.</summary>
    protected Entity()
    {
    }

    public TId Id { get; protected set; }

    public override bool Equals(object? obj) =>
        obj is Entity<TId> other && other.GetType() == GetType() && other.Id.Equals(Id);

    public override int GetHashCode() => HashCode.Combine(GetType(), Id);
}

/// <summary>
/// An aggregate root: the only object in its consistency boundary that the outside world
/// may hold a reference to, and the unit that a transaction locks and saves.
/// </summary>
/// <remarks>
/// Aggregates collect <see cref="IDomainEvent"/>s while executing behaviour. The application
/// layer drains them after a successful save and turns them into outbox rows. Raising events
/// inside the aggregate keeps "what happened" next to the rule that decided it happened.
/// </remarks>
public abstract class AggregateRoot<TId> : Entity<TId>
    where TId : struct, IStronglyTypedId
{
    private readonly List<IDomainEvent> _domainEvents = [];

    protected AggregateRoot(TId id) : base(id)
    {
    }

    protected AggregateRoot()
    {
    }

    /// <summary>Events raised since the aggregate was loaded. Read-only to callers.</summary>
    public IReadOnlyList<IDomainEvent> DomainEvents => _domainEvents;

    protected void Raise(IDomainEvent domainEvent) => _domainEvents.Add(domainEvent);

    public void ClearDomainEvents() => _domainEvents.Clear();
}

/// <summary>
/// Something that happened inside a single aggregate, in the past tense.
/// </summary>
/// <remarks>
/// A <b>domain</b> event is internal to the service and may reference domain types freely.
/// An <b>integration</b> event (Banking.EventContracts) is the public, versioned wire contract.
/// Keeping them separate means you can refactor the domain without breaking other services.
/// </remarks>
public interface IDomainEvent
{
    DateTime OccurredAtUtc { get; }
}

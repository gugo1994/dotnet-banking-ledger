namespace Banking.SharedKernel;

/// <summary>The authenticated principal, as the application layer sees it.</summary>
/// <remarks>
/// Application handlers depend on this interface, not on <c>HttpContext</c>. That keeps the use
/// cases testable and makes it impossible for a Kafka consumer to accidentally read an HTTP
/// identity that does not exist.
/// </remarks>
public interface ICurrentUser
{
    bool IsAuthenticated { get; }

    UserId? UserId { get; }

    /// <summary>The customer this principal represents. Null for staff accounts.</summary>
    CustomerId? CustomerId { get; }

    IReadOnlyCollection<string> Roles { get; }

    bool HasPermission(string permission);

    bool IsInRole(string role);

    /// <summary>
    /// True when the principal may act on the given customer's data: either it IS that customer,
    /// or it holds a staff permission.
    /// </summary>
    bool CanActOnBehalfOf(CustomerId customerId);
}

/// <summary>Thrown when a principal tries to touch another customer's data.</summary>
public sealed class AccountOwnershipException : ForbiddenOperationException
{
    public AccountOwnershipException()
        : base("not_account_owner", "You are not permitted to access this account.")
    {
    }
}

/// <summary>An unauthenticated principal. Used by background workers and consumers.</summary>
/// <remarks>
/// A Kafka consumer has no HTTP identity. Giving it this instead of leaving ICurrentUser
/// unregistered means an ownership check inside a shared handler fails closed rather than
/// throwing a DI resolution error at 3am.
/// </remarks>
public sealed class SystemUser : ICurrentUser
{
    public static readonly SystemUser Instance = new();

    public bool IsAuthenticated => false;

    public UserId? UserId => null;

    public CustomerId? CustomerId => null;

    public IReadOnlyCollection<string> Roles => [];

    public bool HasPermission(string permission) => false;

    public bool IsInRole(string role) => false;

    public bool CanActOnBehalfOf(CustomerId customerId) => false;
}

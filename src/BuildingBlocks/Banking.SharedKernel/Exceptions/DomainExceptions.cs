namespace Banking.SharedKernel;

/// <summary>
/// Base type for every error that represents a *business* problem rather than a bug.
/// </summary>
/// <remarks>
/// <para>WHY an abstract class and not an interface: exceptions must derive from
/// <see cref="Exception"/>, and we want shared state (<see cref="ErrorCode"/>,
/// <see cref="Details"/>) plus a single <c>catch (DomainException)</c> in the middleware.
/// This is a genuine "is-a" relationship, which is the bar for using inheritance.</para>
///
/// <para>The five subclasses below are *categories*, not individual errors. The HTTP layer maps
/// category -> status code, so <c>Banking.AspNetCore</c> never has to know that
/// <c>InsufficientFundsException</c> exists. Services derive concrete exceptions from a category.
/// That is dependency inversion applied to error handling.</para>
/// </remarks>
public abstract class DomainException : Exception
{
    private readonly Dictionary<string, object?> _details = [];

    protected DomainException(string errorCode, string message)
        : base(message) => ErrorCode = errorCode;

    protected DomainException(string errorCode, string message, Exception innerException)
        : base(message, innerException) => ErrorCode = errorCode;

    /// <summary>Stable machine-readable code, e.g. "insufficient_funds". Safe to show clients.</summary>
    public string ErrorCode { get; }

    /// <summary>
    /// Extra, already-masked fields surfaced in the ProblemDetails body.
    /// Never put a full account number, token or password in here.
    /// </summary>
    public IReadOnlyDictionary<string, object?> Details => _details;

    protected DomainException WithDetail(string key, object? value)
    {
        _details[key] = value;
        return this;
    }
}

/// <summary>The requested resource does not exist (or the caller may not know that it does). -> 404.</summary>
public abstract class NotFoundException(string errorCode, string message)
    : DomainException(errorCode, message);

/// <summary>The request conflicts with current state: duplicates, bad state transitions, races. -> 409.</summary>
public abstract class ConflictException(string errorCode, string message)
    : DomainException(errorCode, message);

/// <summary>Syntactically fine, but violates a business rule. -> 422.</summary>
public abstract class BusinessRuleViolationException(string errorCode, string message)
    : DomainException(errorCode, message);

/// <summary>The input itself is invalid. -> 400.</summary>
public class InputValidationException(string errorCode, string message)
    : DomainException(errorCode, message);

/// <summary>Authenticated, but not allowed to do this. -> 403.</summary>
public abstract class ForbiddenOperationException(string errorCode, string message)
    : DomainException(errorCode, message);

// --------------------------------------------------------------------------- money errors --

/// <summary>Arithmetic or comparison was attempted across two different currencies.</summary>
public sealed class CurrencyMismatchException : BusinessRuleViolationException
{
    public CurrencyMismatchException(string expected, string actual)
        : base("currency_mismatch",
               $"Currency mismatch: expected {expected} but got {actual}. " +
               "Cross-currency operations require an explicit FX conversion.")
    {
        Expected = expected;
        Actual = actual;
        WithDetail("expectedCurrency", expected);
        WithDetail("actualCurrency", actual);
    }

    public string Expected { get; }

    public string Actual { get; }
}

public sealed class UnsupportedCurrencyException : InputValidationException
{
    public UnsupportedCurrencyException(string code)
        : base("unsupported_currency", $"Currency '{code}' is not a supported ISO-4217 code.")
        => WithDetail("currency", code);
}

public sealed class InvalidMoneyException(string message)
    : InputValidationException("invalid_money", message);

/// <summary>
/// Optimistic concurrency lost, or PostgreSQL raised a serialization failure / deadlock
/// that survived the retry budget. Clients may safely retry with the same Idempotency-Key.
/// </summary>
public sealed class ConcurrencyConflictException : ConflictException
{
    public ConcurrencyConflictException(string resource, string message)
        : base("concurrency_conflict", message) => WithDetail("resource", resource);

    public ConcurrencyConflictException(string resource)
        : this(resource, $"The {resource} was modified concurrently. Retry the request.")
    {
    }
}

using FluentValidation;

namespace AccountLedgerService.Api.Requests;

/// <summary>
/// Inbound request records and their validators.
/// </summary>
/// <remarks>
/// Separate from the Application commands on purpose: the HTTP contract may need to evolve
/// (a new optional field, a renamed property for API v2) without dragging the use case with it.
/// The controller maps request -> command and supplies the ambient values (correlation id,
/// idempotency key, caller identity) the client never sends in the body.
/// </remarks>
public sealed record OpenAccountRequest(
    Guid CustomerId,
    string Currency,
    decimal OverdraftLimit = 0m,
    decimal LowBalanceThreshold = 0m,
    bool ActivateImmediately = true);

public sealed record AmountRequest(
    decimal Amount,
    string Currency,
    string? ExternalReference = null,
    string? Description = null);

public sealed record TransferRequest(
    Guid SourceAccountId,
    Guid DestinationAccountId,
    decimal Amount,
    string Currency,
    string? Description = null);

public sealed record ChangeAccountStatusRequest(string Status, string Reason);

public sealed record PlaceHoldRequest(
    decimal Amount,
    string Currency,
    string Reason,
    DateTime? ExpiresAtUtc = null,
    string? ExternalReference = null);

public sealed record ReleaseHoldRequest(string Reason);

public sealed record CaptureHoldRequest(decimal Amount, string Currency);

// ------------------------------------------------------------------- validators --

/// <summary>Shared money rules so every endpoint rejects the same things the same way.</summary>
internal static class MoneyRules
{
    public const decimal MaxSingleTransaction = 1_000_000m;

    public static IRuleBuilderOptions<T, decimal> ValidAmount<T>(this IRuleBuilder<T, decimal> rule) =>
        rule.GreaterThan(0m).WithMessage("Amount must be greater than zero.")
            .LessThanOrEqualTo(MaxSingleTransaction)
            .WithMessage($"Amount exceeds the single-transaction limit of {MaxSingleTransaction:N2}.")
            // 4 decimal places is the database column's scale; the domain then enforces the
            // currency's own precision (2 for USD, 0 for JPY).
            .Must(a => decimal.Round(a, 4) == a).WithMessage("Amount has too many decimal places.");

    /// <remarks>
    /// NOTE THE MESSAGE FORM. The <c>WithMessage</c> overload that takes a lambda is handed the
    /// INSTANCE BEING VALIDATED, not the property value — so <c>WithMessage(c =&gt; $"'{c}' ...")</c>
    /// renders the whole request object into a customer-facing string. FluentValidation's
    /// <c>{PropertyValue}</c> placeholder substitutes the offending value instead, which is both
    /// correct and avoids echoing a caller's entire payload back at them.
    /// </remarks>
    public static IRuleBuilderOptions<T, string> ValidCurrency<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty().Length(3)
            .Must(c => Banking.SharedKernel.Currency.TryFromCode(c, out _))
            .WithMessage("'{PropertyValue}' is not a supported ISO-4217 currency code.");
}

public sealed class OpenAccountRequestValidator : AbstractValidator<OpenAccountRequest>
{
    public OpenAccountRequestValidator()
    {
        RuleFor(x => x.CustomerId).NotEmpty();
        RuleFor(x => x.Currency).ValidCurrency();
        RuleFor(x => x.OverdraftLimit).GreaterThanOrEqualTo(0m).LessThanOrEqualTo(100_000m);
        RuleFor(x => x.LowBalanceThreshold).GreaterThanOrEqualTo(0m);
    }
}

public sealed class AmountRequestValidator : AbstractValidator<AmountRequest>
{
    public AmountRequestValidator()
    {
        RuleFor(x => x.Amount).ValidAmount();
        RuleFor(x => x.Currency).ValidCurrency();
        RuleFor(x => x.ExternalReference).MaximumLength(100);
        RuleFor(x => x.Description).MaximumLength(200);
    }
}

public sealed class TransferRequestValidator : AbstractValidator<TransferRequest>
{
    public TransferRequestValidator()
    {
        RuleFor(x => x.SourceAccountId).NotEmpty();
        RuleFor(x => x.DestinationAccountId).NotEmpty()
            .NotEqual(x => x.SourceAccountId)
            .WithMessage("Source and destination account must be different.");
        RuleFor(x => x.Amount).ValidAmount();
        RuleFor(x => x.Currency).ValidCurrency();
        RuleFor(x => x.Description).MaximumLength(200);
    }
}

public sealed class ChangeAccountStatusRequestValidator : AbstractValidator<ChangeAccountStatusRequest>
{
    private static readonly string[] Allowed = ["Active", "Blocked", "Closed"];

    public ChangeAccountStatusRequestValidator()
    {
        RuleFor(x => x.Status).NotEmpty()
            .Must(s => Allowed.Contains(s, StringComparer.OrdinalIgnoreCase))
            .WithMessage($"Status must be one of: {string.Join(", ", Allowed)}.");

        // A status change is an auditable event; an empty reason makes the audit trail useless.
        RuleFor(x => x.Reason).NotEmpty().MinimumLength(3).MaximumLength(200);
    }
}

public sealed class PlaceHoldRequestValidator : AbstractValidator<PlaceHoldRequest>
{
    public PlaceHoldRequestValidator()
    {
        RuleFor(x => x.Amount).ValidAmount();
        RuleFor(x => x.Currency).ValidCurrency();
        RuleFor(x => x.Reason).NotEmpty().MaximumLength(200);
        RuleFor(x => x.ExpiresAtUtc)
            .Must(d => d is null || d > DateTime.UtcNow)
            .WithMessage("Hold expiry must be in the future.")
            .Must(d => d is null || d <= DateTime.UtcNow.AddDays(30))
            .WithMessage("Hold expiry cannot be more than 30 days out.");
    }
}

public sealed class ReleaseHoldRequestValidator : AbstractValidator<ReleaseHoldRequest>
{
    public ReleaseHoldRequestValidator() => RuleFor(x => x.Reason).NotEmpty().MaximumLength(200);
}

public sealed class CaptureHoldRequestValidator : AbstractValidator<CaptureHoldRequest>
{
    public CaptureHoldRequestValidator()
    {
        RuleFor(x => x.Amount).ValidAmount();
        RuleFor(x => x.Currency).ValidCurrency();
    }
}

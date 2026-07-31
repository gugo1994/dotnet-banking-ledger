using Banking.SharedKernel;

namespace AccountLedgerService.Domain.Accounts;

/// <summary>
/// How far below zero an account may go.
/// </summary>
/// <remarks>
/// <para><c>readonly record struct</c>: a single non-negative decimal with value semantics.
/// Modelling it as a type rather than a bare <c>decimal Limit</c> means the rule
/// "no overdraft by default" is expressed as <see cref="None"/> and cannot be confused with
/// some other decimal parameter at a call site.</para>
/// <para>The limit is expressed in the account's own currency, so only the magnitude is stored.</para>
/// </remarks>
public readonly record struct OverdraftPolicy
{
    private OverdraftPolicy(decimal limit) => Limit = limit;

    /// <summary>Magnitude of the permitted negative balance. Always &gt;= 0.</summary>
    public decimal Limit { get; }

    public bool IsAllowed => Limit > 0m;

    /// <summary>The default for every account opened by this system.</summary>
    public static OverdraftPolicy None => default;

    public static OverdraftPolicy Of(decimal limit)
    {
        if (limit < 0m)
        {
            throw new InvalidMoneyException("Overdraft limit cannot be negative; use OverdraftPolicy.None.");
        }

        return new OverdraftPolicy(limit);
    }

    /// <summary>Lowest balance this policy permits, e.g. -500.00 for a 500 limit.</summary>
    public Money MinimumBalance(Currency currency) => Money.Create(-Limit, currency);
}

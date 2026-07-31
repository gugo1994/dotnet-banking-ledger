using System.Globalization;

namespace Banking.SharedKernel;

/// <summary>
/// Marker for the strongly typed identifiers below, used by EF Core convention wiring
/// and by the architecture tests.
/// </summary>
public interface IStronglyTypedId
{
    Guid Value { get; }
}

/// <summary>
/// Identifier types.
/// </summary>
/// <remarks>
/// <para>WHY not just <c>Guid</c> everywhere: <c>Transfer(Guid from, Guid to)</c> compiles happily
/// when you swap the arguments, and the bug only shows up as money in the wrong account.
/// <c>Transfer(AccountId from, AccountId to)</c> at least stops you mixing an AccountId with a
/// CustomerId, and reads better in stack traces and logs.</para>
///
/// <para>WHY <c>readonly record struct</c>: one field, immutable, value equality, no allocation.
/// The tiny cost is that <c>default</c> is <c>Guid.Empty</c>; <see cref="AccountId.IsEmpty"/>
/// style checks and database NOT NULL constraints cover that.</para>
///
/// <para>Version 7 GUIDs (<c>Guid.CreateVersion7()</c>, .NET 9+) are time-ordered, which keeps
/// B-tree index inserts sequential instead of scattering them across the index - a real
/// throughput difference for high-write ledger tables.</para>
/// </remarks>
public readonly record struct CustomerId(Guid Value) : IStronglyTypedId
{
    public static CustomerId New() => new(Guid.CreateVersion7());

    public bool IsEmpty => Value == Guid.Empty;

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);

    public static CustomerId Parse(string value) => new(Guid.Parse(value, CultureInfo.InvariantCulture));
}

public readonly record struct AccountId(Guid Value) : IStronglyTypedId
{
    public static AccountId New() => new(Guid.CreateVersion7());

    public bool IsEmpty => Value == Guid.Empty;

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);

    public static AccountId Parse(string value) => new(Guid.Parse(value, CultureInfo.InvariantCulture));
}

public readonly record struct TransactionId(Guid Value) : IStronglyTypedId
{
    public static TransactionId New() => new(Guid.CreateVersion7());

    public bool IsEmpty => Value == Guid.Empty;

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);

    public static TransactionId Parse(string value) => new(Guid.Parse(value, CultureInfo.InvariantCulture));
}

public readonly record struct JournalEntryId(Guid Value) : IStronglyTypedId
{
    public static JournalEntryId New() => new(Guid.CreateVersion7());

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);
}

public readonly record struct HoldId(Guid Value) : IStronglyTypedId
{
    public static HoldId New() => new(Guid.CreateVersion7());

    public bool IsEmpty => Value == Guid.Empty;

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);

    public static HoldId Parse(string value) => new(Guid.Parse(value, CultureInfo.InvariantCulture));
}

public readonly record struct NotificationId(Guid Value) : IStronglyTypedId
{
    public static NotificationId New() => new(Guid.CreateVersion7());

    public bool IsEmpty => Value == Guid.Empty;

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);

    public static NotificationId Parse(string value) => new(Guid.Parse(value, CultureInfo.InvariantCulture));
}

public readonly record struct UserId(Guid Value) : IStronglyTypedId
{
    public static UserId New() => new(Guid.CreateVersion7());

    public bool IsEmpty => Value == Guid.Empty;

    public override string ToString() => Value.ToString("D", CultureInfo.InvariantCulture);

    public static UserId Parse(string value) => new(Guid.Parse(value, CultureInfo.InvariantCulture));
}

namespace Banking.SharedKernel;

/// <summary>
/// Abstraction over "now".
/// </summary>
/// <remarks>
/// <para>Calling <c>DateTime.UtcNow</c> directly inside domain logic makes time-dependent rules
/// (quiet hours, hold expiry, token lifetime, statement periods) untestable without sleeping.
/// One tiny interface removes that whole class of flaky test.</para>
///
/// <para>UTC EVERYWHERE. Every timestamp stored, logged, published or compared in this system is
/// UTC. Local time is a presentation concern applied at the very edge. A bank that stores local
/// timestamps discovers this during the DST transition, when an hour of transactions appears
/// twice and interest accrual is wrong.</para>
/// </remarks>
public interface IClock
{
    DateTime UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new();

    public DateTime UtcNow => DateTime.UtcNow;
}

namespace Banking.EventContracts;

/// <summary>
/// Handles one integration-event type. Implemented in each service's Application layer.
/// </summary>
/// <remarks>
/// <para>The generic parameter is what lets the consumer host resolve the right handler from DI
/// by payload type, with no reflection-based dispatch table to keep in sync.</para>
/// <para><b>Contract with the host:</b> the handler runs INSIDE a database transaction that also
/// writes the inbox row. So it must (a) be idempotent anyway as a belt-and-braces measure,
/// (b) not swallow exceptions - throwing is how it says "roll back and retry", and (c) never do
/// slow external I/O, because it is holding a database transaction open.</para>
/// </remarks>
public interface IIntegrationEventHandler<TPayload>
    where TPayload : notnull
{
    Task HandleAsync(IntegrationEvent<TPayload> integrationEvent, CancellationToken cancellationToken);
}

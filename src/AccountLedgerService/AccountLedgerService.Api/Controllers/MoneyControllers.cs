using AccountLedgerService.Api.Requests;
using AccountLedgerService.Application.Contracts;
using AccountLedgerService.Application.Holds;
using AccountLedgerService.Application.Money;
using AccountLedgerService.Application.Queries;
using Banking.AspNetCore;
using Banking.Observability;
using Banking.SharedKernel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AccountLedgerService.Api.Controllers;

/// <summary>Cash in.</summary>
[ApiController]
[Route("api/v1")]
[Produces("application/json")]
[Authorize]
public sealed class DepositsController(
    IDepositHandler deposit,
    ILedgerQueries queries,
    ICorrelationContext correlation) : ControllerBase
{
    /// <summary>Credits an account.</summary>
    /// <response code="201">Deposit posted. Body is the completed transaction.</response>
    /// <response code="400">Validation failure or missing Idempotency-Key.</response>
    /// <response code="409">Account not in a state that accepts deposits, or key reuse.</response>
    /// <response code="422">Currency mismatch or other business rule violation.</response>
    [HttpPost("accounts/{accountId:guid}/deposits")]
    [Idempotent]
    [Authorize(Policy = BankingPermissions.MoneyDeposit)]
    [ProducesResponseType<TransactionResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TransactionResponse>> DepositAsync(
        Guid accountId,
        [FromBody] AmountRequest request,
        [FromHeader(Name = IdempotencyFilter.HeaderName)] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var result = await deposit.HandleAsync(
            new DepositCommand(
                new AccountId(accountId), request.Amount, request.Currency,
                idempotencyKey!, correlation.CorrelationId,
                request.ExternalReference, request.Description),
            cancellationToken);

        return CreatedAtAction(nameof(GetDepositAsync), new { transactionId = result.TransactionId }, result);
    }

    [HttpGet("deposits/{transactionId:guid}")]
    [Authorize(Policy = BankingPermissions.TransactionsRead)]
    [ProducesResponseType<TransactionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TransactionResponse>> GetDepositAsync(
        Guid transactionId, CancellationToken cancellationToken) =>
        Ok(await queries.GetTransactionAsync(new TransactionId(transactionId), cancellationToken));
}

/// <summary>Cash out.</summary>
[ApiController]
[Route("api/v1")]
[Produces("application/json")]
[Authorize]
public sealed class WithdrawalsController(
    IWithdrawHandler withdraw,
    ILedgerQueries queries,
    ICorrelationContext correlation) : ControllerBase
{
    /// <summary>
    /// Debits an account.
    /// </summary>
    /// <remarks>
    /// A rejection (422) is still recorded: the failed attempt is persisted and a
    /// <c>bank.money.withdrawal-failed.v1</c> event is published, so the customer is notified and
    /// fraud monitoring can spot repeated failures. Retrying with the SAME Idempotency-Key returns
    /// the same rejection rather than re-evaluating it.
    /// </remarks>
    /// <response code="201">Withdrawal posted.</response>
    /// <response code="422">Insufficient funds, currency mismatch, or account not operational.</response>
    [HttpPost("accounts/{accountId:guid}/withdrawals")]
    [Idempotent]
    [Authorize(Policy = BankingPermissions.MoneyWithdraw)]
    [ProducesResponseType<TransactionResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TransactionResponse>> WithdrawAsync(
        Guid accountId,
        [FromBody] AmountRequest request,
        [FromHeader(Name = IdempotencyFilter.HeaderName)] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var result = await withdraw.HandleAsync(
            new WithdrawCommand(
                new AccountId(accountId), request.Amount, request.Currency,
                idempotencyKey!, correlation.CorrelationId,
                request.ExternalReference, request.Description),
            cancellationToken);

        return CreatedAtAction(nameof(GetWithdrawalAsync), new { transactionId = result.TransactionId }, result);
    }

    [HttpGet("withdrawals/{transactionId:guid}")]
    [Authorize(Policy = BankingPermissions.TransactionsRead)]
    [ProducesResponseType<TransactionResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<TransactionResponse>> GetWithdrawalAsync(
        Guid transactionId, CancellationToken cancellationToken) =>
        Ok(await queries.GetTransactionAsync(new TransactionId(transactionId), cancellationToken));
}

/// <summary>Account-to-account movement inside this bank.</summary>
[ApiController]
[Route("api/v1/transfers")]
[Produces("application/json")]
[Authorize]
public sealed class TransfersController(
    ITransferHandler transfer,
    ILedgerQueries queries,
    ICorrelationContext correlation) : ControllerBase
{
    /// <summary>
    /// Moves money between two accounts atomically.
    /// </summary>
    /// <remarks>Both legs commit in one PostgreSQL transaction - no saga, no compensation.</remarks>
    [HttpPost]
    [Idempotent]
    [Authorize(Policy = BankingPermissions.MoneyTransfer)]
    [ProducesResponseType<TransactionResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TransactionResponse>> TransferAsync(
        [FromBody] TransferRequest request,
        [FromHeader(Name = IdempotencyFilter.HeaderName)] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var result = await transfer.HandleAsync(
            new TransferCommand(
                new AccountId(request.SourceAccountId),
                new AccountId(request.DestinationAccountId),
                request.Amount, request.Currency,
                idempotencyKey!, correlation.CorrelationId, request.Description),
            cancellationToken);

        return CreatedAtAction(nameof(GetTransferAsync), new { transferId = result.TransactionId }, result);
    }

    [HttpGet("{transferId:guid}")]
    [Authorize(Policy = BankingPermissions.TransactionsRead)]
    [ProducesResponseType<TransactionResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<TransactionResponse>> GetTransferAsync(
        Guid transferId, CancellationToken cancellationToken) =>
        Ok(await queries.GetTransactionAsync(new TransactionId(transferId), cancellationToken));
}

/// <summary>Fund reservations: the card-authorisation model.</summary>
[ApiController]
[Route("api/v1/accounts/{accountId:guid}/holds")]
[Produces("application/json")]
[Authorize(Policy = BankingPermissions.HoldsManage)]
public sealed class HoldsController(
    IPlaceHoldHandler placeHold,
    IReleaseHoldHandler releaseHold,
    ICaptureHoldHandler captureHold,
    ICorrelationContext correlation) : ControllerBase
{
    /// <summary>Reserves funds. Reduces available balance; writes no ledger entry.</summary>
    [HttpPost]
    [Idempotent]
    [ProducesResponseType<HoldResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<HoldResponse>> PlaceAsync(
        Guid accountId,
        [FromBody] PlaceHoldRequest request,
        [FromHeader(Name = IdempotencyFilter.HeaderName)] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var result = await placeHold.HandleAsync(
            new PlaceHoldCommand(
                new AccountId(accountId), request.Amount, request.Currency, request.Reason,
                request.ExpiresAtUtc, request.ExternalReference,
                idempotencyKey!, correlation.CorrelationId),
            cancellationToken);

        return Created($"/api/v1/accounts/{accountId}/holds/{result.HoldId}", result);
    }

    /// <summary>Cancels a reservation. Funds become spendable again; no ledger entry.</summary>
    [HttpPost("{holdId:guid}/release")]
    [Idempotent]
    [ProducesResponseType<HoldResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<HoldResponse>> ReleaseAsync(
        Guid accountId,
        Guid holdId,
        [FromBody] ReleaseHoldRequest request,
        [FromHeader(Name = IdempotencyFilter.HeaderName)] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await releaseHold.HandleAsync(
            new ReleaseHoldCommand(
                new AccountId(accountId), new HoldId(holdId), request.Reason,
                idempotencyKey!, correlation.CorrelationId),
            cancellationToken));
    }

    /// <summary>
    /// Settles a reservation. THIS is where the money moves and a journal entry is written.
    /// The captured amount may be lower than the held amount; the difference is released.
    /// </summary>
    [HttpPost("{holdId:guid}/capture")]
    [Idempotent]
    [ProducesResponseType<TransactionResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TransactionResponse>> CaptureAsync(
        Guid accountId,
        Guid holdId,
        [FromBody] CaptureHoldRequest request,
        [FromHeader(Name = IdempotencyFilter.HeaderName)] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var result = await captureHold.HandleAsync(
            new CaptureHoldCommand(
                new AccountId(accountId), new HoldId(holdId), request.Amount, request.Currency,
                idempotencyKey!, correlation.CorrelationId),
            cancellationToken);

        return Created($"/api/v1/transfers/{result.TransactionId}", result);
    }
}

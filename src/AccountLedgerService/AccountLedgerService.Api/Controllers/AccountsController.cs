using AccountLedgerService.Api.Requests;
using AccountLedgerService.Application.Contracts;
using AccountLedgerService.Application.Money;
using AccountLedgerService.Application.Queries;
using Banking.AspNetCore;
using Banking.Observability;
using Banking.SharedKernel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AccountLedgerService.Api.Controllers;

/// <summary>
/// Account lifecycle and balance enquiries.
/// </summary>
/// <remarks>
/// <para><b>What a controller in this codebase is allowed to do:</b> bind and validate HTTP input,
/// map it to a command, call ONE handler, map the result to an HTTP status code. That is all.
/// No DbContext, no business rule, no Kafka, no transaction.</para>
/// <para><b>Versioning</b> is in the URL path (<c>/api/v1/...</c>). Chosen over header or media-type
/// versioning because it is visible in logs, curl-able, and cacheable without a Vary header
/// (ADR-0008). A future v2 gets a new controller, leaving v1 untouched.</para>
/// </remarks>
[ApiController]
[Route("api/v1/accounts")]
[Produces("application/json")]
[Authorize]
public sealed class AccountsController(
    IOpenAccountHandler openAccount,
    IChangeAccountStatusHandler changeStatus,
    ILedgerQueries queries,
    ICorrelationContext correlation) : ControllerBase
{
    /// <summary>Opens a new bank account for a customer.</summary>
    /// <response code="201">Account opened. The Location header points at the new account.</response>
    /// <response code="400">Validation failed, or the Idempotency-Key header is missing.</response>
    /// <response code="403">Caller may not open an account for this customer.</response>
    /// <response code="404">Customer unknown to the ledger (it may not have replicated yet).</response>
    /// <response code="409">Idempotency-Key reused with a different payload.</response>
    [HttpPost]
    [Idempotent]
    [Authorize(Policy = BankingPermissions.AccountsOpen)]
    [ProducesResponseType<AccountResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AccountResponse>> OpenAsync(
        [FromBody] OpenAccountRequest request,
        [FromHeader(Name = IdempotencyFilter.HeaderName)] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var result = await openAccount.HandleAsync(
            new OpenAccountCommand(
                new CustomerId(request.CustomerId),
                request.Currency,
                request.OverdraftLimit,
                request.LowBalanceThreshold,
                request.ActivateImmediately,
                idempotencyKey!,
                correlation.CorrelationId),
            cancellationToken);

        return CreatedAtAction(nameof(GetAsync), new { accountId = result.AccountId }, result);
    }

    /// <summary>Returns a single account.</summary>
    [HttpGet("{accountId:guid}")]
    [Authorize(Policy = BankingPermissions.AccountsRead)]
    [ProducesResponseType<AccountResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AccountResponse>> GetAsync(Guid accountId, CancellationToken cancellationToken) =>
        Ok(await queries.GetAccountAsync(new AccountId(accountId), cancellationToken));

    /// <summary>
    /// Returns ledger balance, available balance and held amount.
    /// </summary>
    /// <remarks>
    /// These are three different numbers. Ledger balance is what the books say; available balance
    /// subtracts active holds; spendable balance adds any agreed overdraft.
    /// </remarks>
    [HttpGet("{accountId:guid}/balance")]
    [Authorize(Policy = BankingPermissions.AccountsRead)]
    [ProducesResponseType<BalanceResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BalanceResponse>> GetBalanceAsync(Guid accountId, CancellationToken cancellationToken) =>
        Ok(await queries.GetBalanceAsync(new AccountId(accountId), cancellationToken));

    /// <summary>
    /// Statement lines, newest first, keyset-paginated.
    /// </summary>
    /// <param name="cursor">Opaque token from the previous page's <c>nextCursor</c>. Omit for page one.</param>
    /// <param name="pageSize">1-200, default 25.</param>
    [HttpGet("{accountId:guid}/transactions")]
    [Authorize(Policy = BankingPermissions.TransactionsRead)]
    [ProducesResponseType<Page<TransactionResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Page<TransactionResponse>>> GetTransactionsAsync(
        Guid accountId,
        [FromQuery] string? cursor,
        [FromQuery] int? pageSize,
        CancellationToken cancellationToken) =>
        Ok(await queries.GetTransactionsAsync(
            new AccountId(accountId), PageRequest.Create(pageSize, cursor), cancellationToken));

    /// <summary>Activates, blocks, unblocks or closes an account. Staff only.</summary>
    /// <remarks>
    /// PATCH rather than PUT: this changes one field of the resource, not the whole thing.
    /// No Idempotency-Key required - a status change is naturally idempotent (setting Blocked
    /// twice leaves it Blocked) and the second call simply fails the state machine.
    /// </remarks>
    [HttpPatch("{accountId:guid}/status")]
    [Authorize(Policy = BankingPermissions.AccountsManageStatus)]
    [ProducesResponseType<AccountResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AccountResponse>> ChangeStatusAsync(
        Guid accountId,
        [FromBody] ChangeAccountStatusRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await changeStatus.HandleAsync(
            new ChangeAccountStatusCommand(
                new AccountId(accountId), request.Status, request.Reason, correlation.CorrelationId),
            cancellationToken));
    }
}

/// <summary>
/// Service-to-service endpoints, not exposed through the public gateway.
/// </summary>
/// <remarks>
/// CustomerService calls this to answer <c>GET /customers/{id}/accounts</c>. It is a SYNCHRONOUS
/// call because the caller needs an immediate, consistent answer for a user-facing screen - the
/// one case where sync beats an event.
/// </remarks>
[ApiController]
[Route("internal/accounts")]
[Authorize(Policy = BankingPermissions.AccountsRead)]
public sealed class InternalAccountsController(ILedgerQueries queries) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<AccountResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<AccountResponse>>> ListForCustomerAsync(
        [FromQuery] Guid customerId, CancellationToken cancellationToken) =>
        Ok(await queries.ListAccountsForCustomerAsync(new CustomerId(customerId), cancellationToken));
}

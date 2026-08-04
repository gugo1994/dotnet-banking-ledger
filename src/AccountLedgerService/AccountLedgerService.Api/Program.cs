using System.Text.Json.Serialization;
using AccountLedgerService.Api.Requests;
using AccountLedgerService.Infrastructure;
using Banking.AspNetCore;
using Banking.Observability;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Scalar.AspNetCore;

// =============================================================================================
// COMPOSITION ROOT for the Account + Ledger service.
//
// Top-level statements (no Main method): the file IS the entry point. Order matters twice -
// service registration order rarely does, but MIDDLEWARE order always does, and it is called
// out at each step below.
// =============================================================================================
var builder = WebApplication.CreateBuilder(args);

const string ServiceName = "account-ledger-service";

// ---------------------------------------------------------------------------- observability --
builder.Services.AddBankingObservability(builder.Configuration, ServiceName);

// ------------------------------------------------------------------------------- web layer --
builder.Services
    .AddControllers(options =>
    {
        // Runs FluentValidation for every bound argument before the action executes.
        options.Filters.Add<ValidationFilter>();

        // Suppress MVC's built-in 400 so every error in this API - validation included - comes
        // out of one place in one shape (ProblemDetails with a correlation id).
        options.SuppressAsyncSuffixInActionNames = false;
    })
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });

builder.Services.Configure<ApiBehaviorOptions>(options =>
    options.SuppressModelStateInvalidFilter = true);

builder.Services.AddValidatorsFromAssemblyContaining<OpenAccountRequestValidator>(ServiceLifetime.Singleton);
builder.Services.AddScoped<ValidationFilter>();

// ProblemDetails for absolutely everything, including framework-generated 404/405.
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ProblemDetailsExceptionHandler>();

// ------------------------------------------------------------------------------- security ---
builder.Services.AddBankingAuthentication(builder.Configuration);

// Brute-force / abuse protection at the edge of this service. The gateway rate-limits too;
// defence in depth means a caller that bypasses the gateway is still bounded.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter("financial", limiter =>
    {
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.PermitLimit = 120;
        limiter.QueueLimit = 0;   // shed load rather than queue it: a queued payment is a timeout
    });
});

// ------------------------------------------------------------------------------ openapi -----
builder.Services.AddOpenApi(options =>
{
    // Keeps the document honest about Idempotency-Key: the binding is optional so the filter can
    // own the rule, but the header is genuinely required. See IdempotencyOpenApiTransformer.
    options.AddOperationTransformer<IdempotencyOpenApiTransformer>();

    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "Banking - Account & Ledger API";
        document.Info.Version = "v1";
        document.Info.Description =
            "Educational production-style core-banking API. Accounts, double-entry ledger, " +
            "deposits, withdrawals, internal transfers and holds. " +
            "All state-changing financial endpoints require an Idempotency-Key header.";
        return Task.CompletedTask;
    });
});

// --------------------------------------------------------------------------- infrastructure --
builder.Services.AddLedgerInfrastructure(builder.Configuration);

var app = builder.Build();

// =============================================================================================
// MIDDLEWARE PIPELINE. Order is the contract.
// =============================================================================================

// 1. Correlation FIRST: every later component, including the exception handler, needs the id.
app.UseCorrelationId();

// 2. Exception handling wraps everything downstream of it.
app.UseExceptionHandler();

// 3. Status-code pages turn a bare 404/405 from routing into a ProblemDetails body too.
app.UseStatusCodePages();

app.UseRateLimiter();

// 4. Authentication (who are you) strictly before authorisation (may you).
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers().RequireRateLimiting("financial");
app.MapBankingHealthChecks();

if (app.Environment.IsDevelopment() || app.Environment.EnvironmentName == "Docker")
{
    app.MapOpenApi();
    app.MapScalarApiReference(options => options.WithTitle("Banking - Account & Ledger API"));
}

// Migrate on startup. Acceptable for local Docker; see the remarks on MigrateLedgerDatabaseAsync
// for why a real deployment does this in a separate step.
await app.Services.MigrateLedgerDatabaseAsync();

await app.RunAsync();

/// <summary>Exposed so WebApplicationFactory can host this service in integration tests.</summary>
public partial class Program;

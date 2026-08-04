using System.Text.Json.Serialization;
using Banking.AspNetCore;
using Banking.Observability;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using NotificationService.Api.Requests;
using NotificationService.Infrastructure;
using Scalar.AspNetCore;

// =============================================================================================
// COMPOSITION ROOT for the Notification service.
//
// Shape and middleware ORDER deliberately mirror AccountLedgerService.Api: the pipeline order is
// a contract (correlation first, then exception handling, then auth), and two services that order
// it differently is how one of them ends up logging without a correlation id.
// =============================================================================================
var builder = WebApplication.CreateBuilder(args);

const string ServiceName = "notification-service";

builder.Services.AddBankingObservability(builder.Configuration, ServiceName);

builder.Services
    .AddControllers(options => options.Filters.Add<ValidationFilter>())
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });

// Suppress MVC's built-in 400 so every error leaves through one ProblemDetails path.
builder.Services.Configure<ApiBehaviorOptions>(options => options.SuppressModelStateInvalidFilter = true);
builder.Services.AddValidatorsFromAssemblyContaining<UpdatePreferencesRequestValidator>(ServiceLifetime.Singleton);
builder.Services.AddScoped<ValidationFilter>();

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ProblemDetailsExceptionHandler>();

builder.Services.AddBankingAuthentication(builder.Configuration);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter("notifications", limiter =>
    {
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.PermitLimit = 240;
        limiter.QueueLimit = 0;
    });
});

builder.Services.AddOpenApi(options =>
{
    // Keeps the document honest about Idempotency-Key: the binding is optional so the filter can
    // own the rule, but the header is genuinely required. See IdempotencyOpenApiTransformer.
    options.AddOperationTransformer<IdempotencyOpenApiTransformer>();

    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "Banking - Notification API";
        document.Info.Version = "v1";
        document.Info.Description =
            "Consumes ledger events from Kafka and delivers customer notifications over e-mail, " +
            "SMS and push. Exposes notification history and preferences. " +
            "Recipients are always returned masked.";
        return Task.CompletedTask;
    });
});

builder.Services.AddNotificationInfrastructure(builder.Configuration);

var app = builder.Build();

// 1. Correlation FIRST: everything downstream, including the exception handler, needs the id.
app.UseCorrelationId();
// 2. Exception handling wraps everything after it.
app.UseExceptionHandler();
// 3. Turns a bare routing 404/405 into ProblemDetails too.
app.UseStatusCodePages();
app.UseRateLimiter();
// 4. Authentication (who) strictly before authorisation (may).
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers().RequireRateLimiting("notifications");
app.MapBankingHealthChecks();

if (app.Environment.IsDevelopment() || app.Environment.EnvironmentName == "Docker")
{
    app.MapOpenApi();
    app.MapScalarApiReference(options => options.WithTitle("Banking - Notification API"));
}

await app.Services.MigrateNotificationDatabaseAsync();

await app.RunAsync();

/// <summary>Exposed so WebApplicationFactory can host this service in integration tests.</summary>
public partial class Program;

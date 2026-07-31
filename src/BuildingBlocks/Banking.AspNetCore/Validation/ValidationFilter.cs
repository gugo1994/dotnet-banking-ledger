using Banking.SharedKernel;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace Banking.AspNetCore;

/// <summary>
/// Runs any registered FluentValidation validator for each bound action argument.
/// </summary>
/// <remarks>
/// <para>This is <b>defence in depth, not the safety net.</b> It rejects malformed input early and
/// gives the caller a good error message, but the financial invariants are re-checked in the
/// domain (see <c>BankAccount.EnsureSufficientFunds</c>). Anything that relies on API-layer
/// validation alone is one new caller - a consumer, a migration script, an admin tool - away from
/// being bypassed.</para>
/// <para>FluentValidation 12 removed automatic MVC integration, so this explicit filter is now the
/// supported way to do it. It is also clearer: you can see exactly when validation runs.</para>
/// </remarks>
public sealed class ValidationFilter(IServiceProvider services) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

        foreach (var argument in context.ActionArguments.Values)
        {
            if (argument is null)
            {
                continue;
            }

            var validatorType = typeof(IValidator<>).MakeGenericType(argument.GetType());
            if (services.GetService(validatorType) is not IValidator validator)
            {
                continue;
            }

            var validationContext = new ValidationContext<object>(argument);
            var result = await validator.ValidateAsync(validationContext, context.HttpContext.RequestAborted);

            foreach (var group in result.Errors.GroupBy(e => e.PropertyName, StringComparer.Ordinal))
            {
                errors[group.Key] = group.Select(e => e.ErrorMessage).ToArray();
            }
        }

        // Model binding failures (a non-numeric amount, a malformed GUID) land here too.
        foreach (var (field, state) in context.ModelState)
        {
            if (state.Errors.Count > 0)
            {
                errors[field] = state.Errors.Select(e => e.ErrorMessage).ToArray();
            }
        }

        if (errors.Count > 0)
        {
            context.Result = new ObjectResult(new ValidationProblemDetails(errors)
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "Validation failed",
                Type = "https://banking.local/problems/validation-failed",
                Extensions = { ["errorCode"] = "validation_failed" },
            })
            { StatusCode = StatusCodes.Status400BadRequest };
            return;
        }

        await next();
    }
}

/// <summary>Guard helpers used by application handlers, so the domain rules read declaratively.</summary>
public static class Guard
{
    public static void AgainstMissing(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InputValidationException("missing_field", $"'{field}' is required.");
        }
    }
}

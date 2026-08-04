using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Banking.AspNetCore;

/// <summary>
/// Marks the <c>Idempotency-Key</c> header as REQUIRED in the generated OpenAPI document.
/// </summary>
/// <remarks>
/// <para>Controllers bind the header as <c>string?</c> so that <see cref="IdempotencyFilter"/> —
/// not MVC model binding — owns the missing-header rule and can return an error that explains what
/// the header is for. The side effect is that OpenAPI would infer the parameter as optional, which
/// is the opposite of the truth: on a financial endpoint the request is rejected without it.</para>
/// <para>This transformer restores the accurate contract, so the published document, the Scalar
/// reference and any generated client all agree with what the server actually enforces.</para>
/// </remarks>
public sealed class IdempotencyOpenApiTransformer : IOpenApiOperationTransformer
{
    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);

        if (operation.Parameters is null)
        {
            return Task.CompletedTask;
        }

        // Microsoft.OpenApi 2.x exposes parameters as the read-only IOpenApiParameter; the
        // concrete OpenApiParameter is what carries settable state.
        foreach (var parameter in operation.Parameters.OfType<OpenApiParameter>())
        {
            if (string.Equals(parameter.Name, IdempotencyFilter.HeaderName, StringComparison.OrdinalIgnoreCase))
            {
                parameter.Required = true;
                parameter.Description ??=
                    "Client-generated unique value (a UUID is ideal) that makes this request safe " +
                    "to retry. Replaying the same key with the same body returns the stored " +
                    "response without a second financial effect; reusing it with a different body " +
                    "is rejected with 409.";
            }
        }

        return Task.CompletedTask;
    }
}

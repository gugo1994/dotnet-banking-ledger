using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EndToEndTests;

/// <summary>
/// Mints a development JWT for the end-to-end tests.
/// </summary>
/// <remarks>
/// DEVELOPMENT ONLY, and the C# twin of <c>scripts/dev-token.py</c>. It exists because
/// IdentityService is not implemented yet (see docs/STATUS.md); once it is, these tests should
/// call <c>POST /api/v1/auth/login</c> instead and this class should be deleted.
/// The symmetric key matches the one the services are started with in <c>.env</c>.
/// </remarks>
internal static class DevToken
{
    private const string SigningKey = "dev-only-signing-key-change-me-0123456789abcdef0123456789abcdef";
    private const string Issuer = "https://localhost/banking-identity";
    private const string Audience = "banking-api";

    private static readonly string[] AllPermissions =
    [
        "accounts:read", "accounts:open", "accounts:manage-status", "transactions:read",
        "money:deposit", "money:withdraw", "money:transfer", "holds:manage",
        "customers:read", "customers:write", "notifications:read", "notifications:write", "audit:read",
    ];

    public static string Mint(Guid customerId, string role = "administrator", int minutes = 60)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["sub"] = customerId.ToString(),
            ["customer_id"] = customerId.ToString(),
            ["jti"] = Guid.NewGuid().ToString(),
            ["iat"] = now,
            ["nbf"] = now,
            ["exp"] = now + (minutes * 60),
            ["iss"] = Issuer,
            ["aud"] = Audience,
            ["http://schemas.microsoft.com/ws/2008/06/identity/claims/role"] = new[] { role },
            ["perm"] = AllPermissions,
        }));

        var signingInput = $"{header}.{payload}";
        var signature = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(SigningKey), Encoding.UTF8.GetBytes(signingInput));

        return $"{signingInput}.{Base64Url(signature)}";
    }

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value)
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

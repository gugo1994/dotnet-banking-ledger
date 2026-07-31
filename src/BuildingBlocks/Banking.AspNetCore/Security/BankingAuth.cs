using System.Security.Claims;
using System.Text;
using Banking.SharedKernel;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Banking.AspNetCore;

/// <summary>Role names. Roles are coarse; permissions (below) are what actually gates endpoints.</summary>
public static class BankingRoles
{
    public const string Customer = "customer";
    public const string Support = "support";
    public const string Auditor = "auditor";
    public const string Administrator = "administrator";
}

/// <summary>
/// Fine-grained permissions carried as <c>perm</c> claims.
/// </summary>
/// <remarks>
/// <b>Why permissions AND roles.</b> Role checks (<c>[Authorize(Roles = "support")]</c>) spread the
/// authorisation model across every controller, so "what can support actually do" becomes a
/// grep exercise, and adding a role means editing every attribute. Permissions invert that: the
/// endpoint declares the capability it needs, and the identity service decides which roles carry
/// which capabilities. Role-to-permission mapping lives in exactly one place
/// (<c>RolePermissions</c> in IdentityService.Domain).
/// </remarks>
public static class BankingPermissions
{
    public const string AccountsRead = "accounts:read";
    public const string AccountsOpen = "accounts:open";
    public const string AccountsManageStatus = "accounts:manage-status";
    public const string TransactionsRead = "transactions:read";
    public const string MoneyDeposit = "money:deposit";
    public const string MoneyWithdraw = "money:withdraw";
    public const string MoneyTransfer = "money:transfer";
    public const string HoldsManage = "holds:manage";
    public const string CustomersRead = "customers:read";
    public const string CustomersWrite = "customers:write";
    public const string NotificationsRead = "notifications:read";
    public const string NotificationsWrite = "notifications:write";
    public const string AuditRead = "audit:read";

    /// <summary>Claim type used for permissions in issued tokens.</summary>
    public const string ClaimType = "perm";

    public static IReadOnlyCollection<string> All =>
    [
        AccountsRead, AccountsOpen, AccountsManageStatus, TransactionsRead,
        MoneyDeposit, MoneyWithdraw, MoneyTransfer, HoldsManage,
        CustomersRead, CustomersWrite, NotificationsRead, NotificationsWrite, AuditRead,
    ];
}

/// <summary>Requires a specific <c>perm</c> claim.</summary>
public sealed class PermissionRequirement(string permission) : IAuthorizationRequirement
{
    public string Permission { get; } = permission;
}

public sealed class PermissionHandler : AuthorizationHandler<PermissionRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(requirement);

        // Administrators are not implicitly allowed everything: the identity service issues
        // administrators an explicit permission set, so a token audit shows exactly what a
        // principal could do at the time it was issued.
        if (context.User.HasClaim(BankingPermissions.ClaimType, requirement.Permission))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}

public sealed class HttpCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    public const string CustomerIdClaim = "customer_id";

    private ClaimsPrincipal? Principal => accessor.HttpContext?.User;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;

    public UserId? UserId =>
        Guid.TryParse(Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
            ? new UserId(id)
            : null;

    public CustomerId? CustomerId =>
        Guid.TryParse(Principal?.FindFirstValue(CustomerIdClaim), out var id)
            ? new CustomerId(id)
            : null;

    public IReadOnlyCollection<string> Roles =>
        Principal?.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray() ?? [];

    public bool HasPermission(string permission) =>
        Principal?.HasClaim(BankingPermissions.ClaimType, permission) == true;

    public bool IsInRole(string role) => Principal?.IsInRole(role) == true;

    public bool CanActOnBehalfOf(CustomerId customerId) =>
        CustomerId == customerId
        || IsInRole(BankingRoles.Support)
        || IsInRole(BankingRoles.Administrator);
}

public static class BankingAuthExtensions
{
    /// <summary>
    /// Registers JWT bearer authentication plus a policy per permission.
    /// </summary>
    /// <remarks>
    /// <para>HS256 with a shared secret is used here because this repository must run from a single
    /// <c>docker compose up</c> with no external identity provider. A real bank uses asymmetric
    /// keys (RS256/ES256) from a dedicated OAuth2/OIDC provider so that resource servers only ever
    /// hold a PUBLIC key and cannot mint tokens. See ADR-0011 and docs/10-security.md.</para>
    /// <para><c>ClockSkew = 30s</c> instead of the 5-minute default: a five-minute grace period on
    /// a fifteen-minute access token is a very large window for a stolen token.</para>
    /// </remarks>
    public static IServiceCollection AddBankingAuthentication(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var signingKey = configuration["Jwt:SigningKey"]
            ?? throw new InvalidOperationException(
                "Jwt:SigningKey is not configured. Set it via environment variable Jwt__SigningKey " +
                "or user-secrets. It is never committed to the repository.");

        if (Encoding.UTF8.GetByteCount(signingKey) < 32)
        {
            throw new InvalidOperationException("Jwt:SigningKey must be at least 32 bytes for HS256.");
        }

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false; // keep "sub" as "sub" instead of the legacy remap
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = configuration["Jwt:Issuer"],
                    ValidateAudience = true,
                    ValidAudience = configuration["Jwt:Audience"],
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)),
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30),
                    NameClaimType = "sub",
                    RoleClaimType = ClaimTypes.Role,
                };
            });

        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(null)
            .AddDefaultPolicyConfigured();

        services.AddSingleton<IAuthorizationHandler, PermissionHandler>();
        services.AddHttpContextAccessor();
        services.AddScoped<ICurrentUser, HttpCurrentUser>();

        services.AddAuthorization(options =>
        {
            foreach (var permission in BankingPermissions.All)
            {
                options.AddPolicy(permission, policy =>
                {
                    policy.RequireAuthenticatedUser();
                    policy.AddRequirements(new PermissionRequirement(permission));
                });
            }

            options.AddPolicy(BankingRoles.Administrator, p => p.RequireRole(BankingRoles.Administrator));
            options.AddPolicy(BankingRoles.Auditor, p => p.RequireRole(BankingRoles.Auditor, BankingRoles.Administrator));
        });

        return services;
    }

    private static AuthorizationBuilder AddDefaultPolicyConfigured(this AuthorizationBuilder builder) =>
        builder.SetDefaultPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
}

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AccountLedgerService.Infrastructure.Persistence;

/// <summary>
/// Builds a <see cref="LedgerDbContext"/> for design-time tooling only.
/// </summary>
/// <remarks>
/// <para>Without this, <c>dotnet ef migrations add</c> boots the API's whole composition root -
/// which demands a JWT signing key, a Kafka broker and a live database that a developer scaffolding
/// a migration has no reason to have. EF Core looks for this interface first and uses it if found.</para>
/// <para>The connection string here is never used to CONNECT during <c>migrations add</c>; the
/// tooling only needs a provider so it can build the relational model. It is read from
/// <c>LEDGER_DB_CONNECTION</c> when present so that <c>dotnet ef database update</c> also works.</para>
/// </remarks>
public sealed class LedgerDbContextFactory : IDesignTimeDbContextFactory<LedgerDbContext>
{
    private const string DesignTimeFallback =
        "Host=localhost;Port=5432;Database=banking_ledger;Username=ledger_svc;Password=dev_ledger_pwd";

    public LedgerDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("LEDGER_DB_CONNECTION") ?? DesignTimeFallback;

        var options = new DbContextOptionsBuilder<LedgerDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .Options;

        return new LedgerDbContext(options);
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Remit.Infrastructure.Persistence;

/// <summary>
/// Used only by the <c>dotnet ef</c> tooling, for scaffolding migrations and for
/// applying them to a local database.
///
/// Generating a migration only inspects the model and never connects, so the
/// fallback below is a placeholder. Applying one does connect, which is why the real
/// connection string is read from the environment: a working credential must never
/// be committed to the repository.
/// </summary>
public sealed class RemitDbContextFactory : IDesignTimeDbContextFactory<RemitDbContext>
{
    /// <summary>Set this to point the EF tooling at a real database.</summary>
    public const string ConnectionStringVariable = "REMIT_CONNECTIONSTRING";

    private const string PlaceholderConnectionString =
        "Server=localhost,1433;Database=Remit;User Id=sa;Password=placeholder;TrustServerCertificate=True";

    public RemitDbContext CreateDbContext(string[] args)
    {
        var connectionString =
            Environment.GetEnvironmentVariable(ConnectionStringVariable) ?? PlaceholderConnectionString;

        var options = new DbContextOptionsBuilder<RemitDbContext>()
            .UseSqlServer(connectionString)
            .Options;

        return new RemitDbContext(options);
    }
}

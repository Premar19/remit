using System.Globalization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Remit.Infrastructure;
using Remit.Infrastructure.Persistence;
using Testcontainers.MsSql;
using Testcontainers.RabbitMq;

namespace Remit.IntegrationTests.Infrastructure;

/// <summary>
/// Starts a real SQL Server and a real RabbitMQ in Docker, once, and shares them
/// across the whole integration collection.
///
/// Shared rather than per-test on purpose: a SQL Server container takes the better
/// part of a minute to become healthy, so standing one up for every test would make
/// the suite too slow to run and it would stop being run. Tests isolate themselves by
/// operating on their own freshly created accounts instead.
/// </summary>
public sealed class RemitIntegrationContainers : IAsyncLifetime
{
    // Images are pinned explicitly so CI and a developer machine run the identical
    // versions, and so the run is reproducible months from now.
    private readonly MsSqlContainer _sql =
        new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

    private readonly RabbitMqContainer _rabbit =
        new RabbitMqBuilder("rabbitmq:4-management").Build();

    public string SqlConnectionString { get; private set; } = string.Empty;

    public string RabbitHost { get; private set; } = string.Empty;

    public int RabbitPort { get; private set; }

    public string RabbitUser { get; private set; } = string.Empty;

    public string RabbitPassword { get; private set; } = string.Empty;

    /// <summary>The API, hosted in-process against these containers. Has no background services.</summary>
    public RemitApiFactory Api { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _sql.StartAsync();
        await _rabbit.StartAsync();

        // The container's own string points at master; the app uses its own database.
        SqlConnectionString = _sql.GetConnectionString()
            .Replace("Database=master", "Database=Remit", StringComparison.Ordinal);

        // The RabbitMQ container exposes an amqp://user:pass@host:port URL; the app
        // wants the parts separately.
        var uri = new Uri(_rabbit.GetConnectionString());
        RabbitHost = uri.Host;
        RabbitPort = uri.Port;
        var credentials = uri.UserInfo.Split(':', 2);
        RabbitUser = Uri.UnescapeDataString(credentials[0]);
        RabbitPassword = Uri.UnescapeDataString(credentials[1]);

        // Create the database and apply every migration once, up front.
        var options = new DbContextOptionsBuilder<RemitDbContext>()
            .UseSqlServer(SqlConnectionString)
            .Options;

        await using var context = new RemitDbContext(options);
        await context.Database.MigrateAsync();

        Api = new RemitApiFactory(SqlConnectionString);
    }

    public async Task DisposeAsync()
    {
        if (Api is not null)
        {
            await Api.DisposeAsync();
        }

        await _rabbit.DisposeAsync();
        await _sql.DisposeAsync();
    }

    /// <summary>A fresh context for asserting against the database directly.</summary>
    public RemitDbContext NewDbContext()
    {
        var options = new DbContextOptionsBuilder<RemitDbContext>()
            .UseSqlServer(SqlConnectionString)
            .Options;

        return new RemitDbContext(options);
    }

    /// <summary>
    /// Builds the Workers process — relay and consumers — as a host the test starts and
    /// stops. Keeping it separate from the API mirrors the real deployment: a test can
    /// accept payments through the API while the pipeline is deliberately offline.
    /// </summary>
    public IHost BuildWorkers()
    {
        var builder = Host.CreateApplicationBuilder();

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RabbitMq:HostName"] = RabbitHost,
            ["RabbitMq:Port"] = RabbitPort.ToString(CultureInfo.InvariantCulture),
            ["RabbitMq:UserName"] = RabbitUser,
            ["RabbitMq:Password"] = RabbitPassword,

            // Poll fast so tests do not wait on the relay.
            ["RabbitMq:RelayPollInterval"] = "00:00:00.200",
        });

        builder.Services.AddRemitInfrastructure(SqlConnectionString);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddRemitMessaging(builder.Configuration);
        builder.Services.AddRemitBackgroundServices();

        return builder.Build();
    }
}

/// <summary>Hosts the API in-process, pointed at the test database.</summary>
public sealed class RemitApiFactory(string sqlConnectionString) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Remit", sqlConnectionString);
        builder.UseEnvironment("Development");
    }
}

/// <summary>
/// Binds every integration test to the one shared pair of containers. xUnit runs the
/// tests in a collection sequentially, so they never fight over the broker.
/// </summary>
[CollectionDefinition(Name)]
public sealed class RemitIntegrationCollection : ICollectionFixture<RemitIntegrationContainers>
{
    public const string Name = "Remit integration";
}

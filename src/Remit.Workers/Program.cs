using Remit.Infrastructure;

var builder = Host.CreateApplicationBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Remit")
    ?? throw new InvalidOperationException(
        "Connection string 'Remit' is not configured. Set ConnectionStrings__Remit " +
        "or add it with 'dotnet user-secrets set \"ConnectionStrings:Remit\" \"...\"'.");

builder.Services.AddRemitInfrastructure(connectionString);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddRemitMessaging(builder.Configuration);

// The relay and the ledger consumer. This is the only process that talks to
// RabbitMQ; the API just writes outbox rows.
builder.Services.AddRemitBackgroundServices();

var host = builder.Build();

await host.RunAsync();

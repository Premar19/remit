using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Remit.Application.Abstractions;
using Remit.Infrastructure.Messaging;
using Remit.Infrastructure.Persistence;

namespace Remit.Infrastructure;

/// <summary>
/// One place where Infrastructure states what it provides. The API and the Workers
/// both call this, so the two processes cannot drift apart in how they reach the
/// database.
/// </summary>
public static class DependencyInjection
{
    public static IServiceCollection AddRemitInfrastructure(
        this IServiceCollection services,
        string connectionString)
    {
        services.AddDbContext<RemitDbContext>(options =>
            options.UseSqlServer(connectionString, sqlServer =>
                // Transient faults are normal against a containerised or cloud
                // database; retrying them here keeps them out of the use cases.
                sqlServer.EnableRetryOnFailure(
                    maxRetryCount: 5,
                    maxRetryDelay: TimeSpan.FromSeconds(10),
                    errorNumbersToAdd: null)));

        services.AddScoped<IAccountRepository, AccountRepository>();
        services.AddScoped<IPaymentRepository, PaymentRepository>();
        services.AddScoped<IUnitOfWork, UnitOfWork>();

        return services;
    }

    /// <summary>
    /// Registers the broker connection and publisher.
    ///
    /// Note the API does not call this. The API never publishes: it writes outbox
    /// rows and nothing else, which is what keeps a broker outage from ever failing
    /// a payment request.
    /// </summary>
    public static IServiceCollection AddRemitMessaging(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<RabbitMqOptions>(configuration.GetSection(RabbitMqOptions.SectionName));

        // One connection per process, shared by the relay and every consumer.
        services.AddSingleton<RabbitMqConnectionProvider>();
        services.AddSingleton<IMessagePublisher, RabbitMqPublisher>();

        return services;
    }

    /// <summary>Registers the background services that make up the Workers process.</summary>
    public static IServiceCollection AddRemitBackgroundServices(this IServiceCollection services)
    {
        services.AddHostedService<OutboxRelay>();
        services.AddHostedService<LedgerConsumer>();
        services.AddHostedService<CompensationConsumer>();

        return services;
    }
}

using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    /// <summary>Registers the Mindbody SDK client, the staff-token provider and the studio services. Refuses to start without credentials.</summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MindbodySettings.Load(configuration);   // fails fast on a missing / blank setting
        services.AddSingleton(settings);
        services.TryAddTimeProvider();

        services.AddMindbodyPublicApiClient(options =>
        {
            options.ApiKey = settings.ApiKey;
            options.Environment = ServerEnvironment.Production;
            if (settings.BaseUrl is not null)
                options.Server.Default.Production.BaseUrl = settings.BaseUrl;   // verbatim override
            options.Timeout = TimeSpan.FromSeconds(15);                         // per attempt (the sandbox can take 10s+)
            options.Retry = new RetryOptions { MaxRetries = 1 };                // reads; writes pass MaxRetries = 0
            // Client details and the password travel in request bodies: never log them.
            options.Logging = new LoggingOptions { LogRequestBody = false, LoggerFactory = null };
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<StudioGateway>();
        services.AddScoped<StudioCatalogService>();
        services.AddScoped<StudioBookingService>();
        return services;
    }

    private static void TryAddTimeProvider(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
    }
}

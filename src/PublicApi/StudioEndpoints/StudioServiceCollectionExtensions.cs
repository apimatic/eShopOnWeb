using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Mindbody SDK client and the studio services. The host refuses to start when a required
    /// <c>Mindbody:</c> setting is missing or blank (the message names the key, never a value).
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MindbodySettings.Load(configuration);
        var missing = settings.MissingKeys();
        if (missing.Count > 0)
            throw new InvalidOperationException("Mindbody is not configured. Set: " + string.Join(", ", missing)
                + " (user-secrets, environment or another configuration source).");

        services.AddSingleton(settings);
        services.TryAddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
        {
            options.ApiKey = settings.ApiKey;   // set explicitly: the SDK's own environment fallback is never what supplies it
            options.Timeout = TimeSpan.FromSeconds(8);   // per attempt; StudioHttp.Budget bounds the whole call
            options.Retry = new RetryOptions { MaxRetries = 2 };   // only GETs are ever resent; writes are POSTs
            // Bodies carry client profiles and the staff password: never logged. LoggerFactory is filled from the host.
            options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl;
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<Converge>();
        services.AddSingleton(sp => new ReferenceCache(sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new CancelledBookings(sp.GetRequiredService<TimeProvider>()));
        services.AddScoped<StudioService>();
        return services;
    }
}

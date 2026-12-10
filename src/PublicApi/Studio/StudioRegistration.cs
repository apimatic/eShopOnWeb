using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioRegistration
{
    /// <summary>Registers the Mindbody SDK client and the studio services. Throws at startup if a setting is missing.</summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MindbodySettings.Load(configuration);
        services.AddSingleton(settings);
        services.AddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
        {
            // Credentials come only from configuration (user-secrets / environment), never from code.
            options.ApiKey = settings.ApiKey;
            // Each attempt is short and GETs retry once, so a whole call stays well inside the 20 s request budget.
            options.Timeout = TimeSpan.FromSeconds(8);
            options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(500) };
            // Request bodies carry personal data and the staff password: never log them.
            options.Logging = options.Logging with { LogRequestBody = false };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl; // verbatim override
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5) // the client is a singleton: keep DNS fresh over weeks
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteClock>();
        services.AddSingleton<StudioService>();
        return services;
    }
}

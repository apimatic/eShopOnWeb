using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioRegistration
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        // Every part of the credential must be present or the host refuses to start.
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .ValidateOnStart();

        // The client is a singleton built once, on first use, from the same section. The API key is always assigned
        // here, so the SDK's own environment variable can never silently supply a different one.
        services.AddMindbodyPublicApiClient(options =>
            {
                var s = configuration.GetSection(MindbodySettings.SectionName).Get<MindbodySettings>() ?? new MindbodySettings();
                options.ApiKey = s.ApiKey;
                options.Environment = ServerEnvironment.Production;
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                    options.Server.Default.Production.BaseUrl = s.BaseUrl; // used verbatim
                options.Timeout = TimeSpan.FromSeconds(8);                // per attempt; the 25 s request budget is the total
                options.Retry = new RetryOptions { MaxRetries = 2 };      // reads; every write passes MaxRetries = 0 itself
                // Assigned explicitly so MINDBODY_PUBLIC_API_LOG can never switch body logging on; the container's
                // logger is used for the request/response lines, and request bodies (client PII) are never logged.
                options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<StaffTokenService>();
        services.AddSingleton<StudioGateway>();
        services.AddSingleton<SiteClock>();
        services.AddSingleton<StudioClaims>();
        services.AddScoped<StudioService>();
        services.AddHostedService<StudioClaimSweeper>();
        return services;
    }
}

using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        // The settings are checked when the host starts: a missing key stops the app, it is not found by the first shopper.
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SECTION))
            .ValidateOnStart();

        services.AddMindbodyPublicApiClient(options =>
            {
                // Runs when the client is first resolved: a changed secret needs a restart.
                var settings = MindbodySettings.Load(configuration);
                options.ApiKey = settings.ApiKey;
                // The default of 100 s per attempt is far longer than a shopper waits; the endpoint adds a total budget.
                options.Timeout = TimeSpan.FromSeconds(8);
                options.Retry = new MindbodyPublicApi.Core.Configuration.RetryOptions { MaxRetries = 2 };
                // Request bodies carry personal data and the studio password: never log them.
                options.Logging = new MindbodyPublicApi.Core.Configuration.LoggingOptions { LogRequestBody = false, LoggerFactory = options.Logging.LoggerFactory };
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client lives as long as the process: recycle connections so DNS changes are picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<SiteClock>();
        services.AddSingleton<MindbodyGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}

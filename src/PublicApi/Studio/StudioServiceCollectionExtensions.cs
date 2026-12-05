using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudioBookings(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
        {
            // The callback runs once, when the client is first resolved. Settings are read from the configuration directly.
            var settings = configuration.GetSection(MindbodySettings.SectionName).Get<MindbodySettings>() ?? new MindbodySettings();

            // asked on every request, so a rotated key needs no restart
            options.ApiKeyProvider = _ => ValueTask.FromResult<string?>(configuration[$"{MindbodySettings.SectionName}:ApiKey"]);
            options.Timeout = TimeSpan.FromSeconds(6); // per attempt; the whole request is bounded at 20 s by MindbodyGateway.Budget
            options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(300), MaxJitter = TimeSpan.FromMilliseconds(100) };
            options.Logging = new LoggingOptions { LogRequestBody = false }; // bodies carry personal data and credentials
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl;
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioSiteContext>();
        services.AddSingleton<StudioCatalogService>();
        services.AddScoped<StudioBookingService>();
        return services;
    }
}

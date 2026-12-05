using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>Registers the Mindbody client (once, long-lived) and the studio services.</summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SECTION))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();
        services.TryAddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
            {
                // Built once, when the client is first resolved: a rotated secret needs a restart.
                var settings = configuration.GetSection(MindbodySettings.SECTION).Get<MindbodySettings>() ?? new MindbodySettings();
                options.ApiKey = settings.ApiKey;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl!;
                // Per attempt; the request's total budget is enforced by StudioService.
                options.Timeout = TimeSpan.FromSeconds(6);
                options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<StudioTokenProvider>();
        services.AddSingleton<StudioClock>();
        services.AddScoped<StudioService>();
        return services;
    }
}

using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SECTION))
            .ValidateOnStart(); // the host refuses to start with a missing or blank setting
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>());

        services.AddMindbodyPublicApiClient(options =>
            {
                var settings = configuration.GetSection(MindbodySettings.SECTION).Get<MindbodySettings>() ?? new MindbodySettings();
                options.ApiKey = settings.ApiKey;
                // one attempt may take 10 s; the whole inbound request is bounded to 25 s by MindbodyGateway.StartBudget
                options.Timeout = TimeSpan.FromSeconds(10);
                options.Retry = new RetryOptions
                {
                    MaxRetries = 2,
                    Delay = TimeSpan.FromMilliseconds(500),
                    MaxJitter = TimeSpan.FromMilliseconds(250),
                };
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl; // used verbatim
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5), // the client lives for weeks: keep DNS fresh
            });

        services.AddSingleton<StudioTokenService>();
        services.AddSingleton<MindbodyGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}

using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class MindbodyServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .ValidateOnStart();

        services.AddMindbodyPublicApiClient(options =>
            {
                // sp-free: read configuration directly. The API key is asked per request so a rotated key is picked up.
                var section = configuration.GetSection(MindbodySettings.SectionName);
                options.ApiKeyProvider = _ => new System.Threading.Tasks.ValueTask<string?>(section[nameof(MindbodySettings.ApiKey)]);
                var baseUrl = section[nameof(MindbodySettings.BaseUrl)];
                if (!string.IsNullOrWhiteSpace(baseUrl))
                    options.Server.Default.Production.BaseUrl = baseUrl;
                options.Timeout = TimeSpan.FromSeconds(8);                  // per attempt
                options.Retry = new MindbodyPublicApi.Core.Configuration.RetryOptions { MaxRetries = 1 };
                options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioSiteFacts>();
        services.AddSingleton<StudioLocks>();
        services.AddScoped<StudioService>();
        return services;
    }
}

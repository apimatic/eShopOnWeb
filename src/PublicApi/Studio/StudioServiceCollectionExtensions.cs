using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>Registers the Mindbody SDK client and the studio services; refuses to start when settings are missing.</summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MindbodySettings.SectionName);

        services.AddOptions<MindbodySettings>().Bind(section).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>());

        services.AddMindbodyPublicApiClient(options =>
            {
                // Runs once, when the client is first resolved. The API key is read through a provider so a
                // rotated key is picked up from configuration without a restart.
                options.ApiKeyProvider = _ => ValueTask.FromResult<string?>(section["ApiKey"]);
                options.Timeout = TimeSpan.FromSeconds(8);                 // per attempt; the gateway bounds the whole request
                options.Retry = new RetryOptions { MaxRetries = 2 };       // reads; writes pass MaxRetries = 0 per call

                var baseUrl = section["BaseUrl"];
                if (!string.IsNullOrWhiteSpace(baseUrl))
                {
                    options.Server.Default.Production.BaseUrl = baseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<StaffTokenService>();
        services.AddSingleton<MindbodyGateway>();
        services.AddScoped<StudioClaimStore>();
        services.AddScoped<StudioService>();
        return services;
    }
}

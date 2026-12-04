using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioSetup
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodyOptions>()
            .Bind(configuration.GetSection(MindbodyOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MindbodyOptions>, MindbodyOptionsValidator>());

        // The callback runs once, when the client is first resolved. Only the base URL is frozen by it; the API
        // key is asked of the provider on every request, so a rotated key (reloadable config source) is picked up.
        services.AddMindbodyPublicApiClient(options =>
            {
                var section = configuration.GetSection(MindbodyOptions.SectionName);
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the 30s request budget is in StudioGateway
                options.Retry = new RetryOptions { MaxRetries = 2 }; // reads only: writes are sent with MaxRetries 0
                options.ApiKeyProvider = _ => new ValueTask<string?>(configuration[MindbodyOptions.SectionName + ":ApiKey"]);

                var baseUrl = section["BaseUrl"];
                if (!string.IsNullOrWhiteSpace(baseUrl))
                    options.Server.Default.Production.BaseUrl = baseUrl;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<StudioStaffToken>();
        services.AddSingleton<StudioSiteCache>();
        services.AddScoped<StudioGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}

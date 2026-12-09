using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>Registers the Mindbody client and the studio services. Settings come from the <c>Mindbody:</c> section.</summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MindbodySettings.SectionName);

        services.AddOptions<MindbodySettings>().Bind(section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();

        services.AddMindbodyPublicApiClient(options =>
            {
                // the key is asked on every request, so a rotated key needs no restart
                options.ApiKeyProvider = _ => new ValueTask<string?>(section["ApiKey"]);
                // per attempt; the whole caller-visible budget is MindbodyGateway.Budget
                options.Timeout = TimeSpan.FromSeconds(6);
                options.Retry = new RetryOptions { MaxRetries = 1 };
                options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
                var baseUrl = section["BaseUrl"];
                if (!string.IsNullOrWhiteSpace(baseUrl))
                    options.Server.Default.Production.BaseUrl = baseUrl; // verbatim
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // the client is a singleton that lives for weeks: recycle connections so DNS changes are seen
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}

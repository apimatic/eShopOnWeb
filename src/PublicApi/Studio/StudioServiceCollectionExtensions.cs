using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MindbodyOptions>, MindbodyOptionsValidator>();
        services.AddOptions<MindbodyOptions>()
            .Bind(configuration.GetSection(MindbodyOptions.SectionName))
            .ValidateOnStart(); // the host refuses to start when a Mindbody setting is missing or blank

        services.TryAddSingleton(TimeProvider.System);

        // The client is built once, when first resolved. Credentials rotate with a restart; the staff TOKEN is re-issued on its own.
        services.AddMindbodyPublicApiClient(options =>
            {
                var mindbody = configuration.GetSection(MindbodyOptions.SectionName).Get<MindbodyOptions>() ?? new MindbodyOptions();
                options.ApiKey = mindbody.ApiKey;
                if (!string.IsNullOrWhiteSpace(mindbody.BaseUrl))
                    options.Server.Default.Production.BaseUrl = mindbody.BaseUrl; // used verbatim
                options.Timeout = TimeSpan.FromSeconds(8);                       // per attempt; the request budget is 25 s
                options.Retry = new RetryOptions { MaxRetries = 2 };             // only idempotent verbs are retried; writes never
                // Logging.LogRequestBody stays at its default (off): bodies carry addresses, birth dates and the staff password.
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteClock>();
        services.AddScoped<StudioClients>();
        services.AddScoped<StudioService>();
        return services;
    }
}

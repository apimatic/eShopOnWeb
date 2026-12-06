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

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the studio features: the <c>Mindbody:</c> settings (validated at startup, the host refuses to start
    /// when one is missing or blank), the long-lived SDK client, the staff token cache, the site clock and the service.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MindbodyOptions>, MindbodyOptionsValidator>();
        services.AddOptions<MindbodyOptions>()
            .Bind(configuration.GetSection(MindbodyOptions.SectionName))
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
            {
                // Read live from configuration on every request, so a rotated key reaches the next call when the
                // configuration source reloads.
                options.ApiKeyProvider = _ => ValueTask.FromResult<string?>(configuration[$"{MindbodyOptions.SectionName}:ApiKey"]);

                var baseUrl = configuration[$"{MindbodyOptions.SectionName}:BaseUrl"];
                if (!string.IsNullOrWhiteSpace(baseUrl))
                    options.Server.Default.Production.BaseUrl = baseUrl; // used verbatim

                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded in StudioService
                // Only reads are resent by the SDK (GET); writes are never added to IdempotentMethods: the app owns them.
                options.Retry = new RetryOptions { MaxRetries = 2 };
                // Request bodies carry personal data: never log them.
                options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<SiteClock>();
        services.AddScoped<StudioService>();
        return services;
    }
}

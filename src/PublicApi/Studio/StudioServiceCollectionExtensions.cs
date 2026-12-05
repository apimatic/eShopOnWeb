using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout; the whole call is bounded by <see cref="MindbodyGateway.Budget"/>.</summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(20);

    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        // The host refuses to start when a required Mindbody setting is missing or blank.
        services.AddOptions<MindbodyOptions>()
            .Bind(configuration.GetSection(MindbodyOptions.SectionName))
            .Validate(
                MindbodyOptions.IsValid,
                "Mindbody:ApiKey, Mindbody:SiteId, Mindbody:Username and Mindbody:Password must all be set "
                + "(for example with dotnet user-secrets), and Mindbody:BaseUrl, when set, must be an absolute URL.")
            .ValidateOnStart();

        services.AddMindbodyPublicApiClient(options =>
            {
                options.Timeout = AttemptTimeout;
                options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromSeconds(1) };
                options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };

                // Read on every request, so a rotated ApiKey is picked up without a restart.
                options.ApiKeyProvider = _ => ValueTask.FromResult<string?>(configuration[$"{MindbodyOptions.SectionName}:ApiKey"]);

                var baseUrl = configuration[$"{MindbodyOptions.SectionName}:BaseUrl"];
                if (!string.IsNullOrWhiteSpace(baseUrl))
                    options.Server.Default.Production.BaseUrl = baseUrl;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioClock>();
        services.AddScoped<StudioService>();
        return services;
    }
}

using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    private const string HttpClientName = "Mindbody";

    /// <summary>
    /// Registers the studio integration. The <c>Mindbody:</c> section must hold ApiKey, SiteId, Username and Password
    /// (user-secrets or host configuration); the host refuses to start without them.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services)
    {
        services.AddOptions<MindbodySettings>()
            .BindConfiguration(MindbodySettings.SECTION)
            .Validate(MindbodySettings.IsValid,
                "Mindbody:ApiKey, Mindbody:SiteId, Mindbody:Username and Mindbody:Password must all be configured (user-secrets or environment).")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        // One long-lived client; the options are captured when it is first resolved (a rotated secret needs a restart).
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MindbodySettings>>().Value;
            var options = new MindbodyPublicApiClientOptions
            {
                ApiKey = settings.ApiKey,
                Timeout = TimeSpan.FromSeconds(8), // per attempt; the total is bounded by MindbodyGateway
                Retry = new RetryOptions { MaxRetries = 1 },
                Logging = new LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>(), LogRequestBody = false },
                Environment = ServerEnvironment.Production
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl; // verbatim override
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MindbodyPublicApiClient(http, options);
        });

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<StudioTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioSiteFacts>();
        services.AddScoped<StudioClaimStore>();
        services.AddScoped<StudioService>();
        return services;
    }
}

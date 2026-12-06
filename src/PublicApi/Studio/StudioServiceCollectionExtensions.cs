using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    private const string HttpClientName = "Mindbody";

    /// <summary>
    /// Registers the studio integration. The host refuses to start when any of the four Mindbody
    /// credentials is missing or blank (each part is checked on its own).
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodyOptions>()
            .Bind(configuration.GetSection(MindbodyOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Mindbody:ApiKey is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.SiteId), "Mindbody:SiteId is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Username), "Mindbody:Username is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Password), "Mindbody:Password is not configured.")
            .Validate(o => string.IsNullOrWhiteSpace(o.BaseUrl) || Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _),
                "Mindbody:BaseUrl is not an absolute URL.")
            .ValidateOnStart();

        services.AddTransient<MindbodySentinelDateHandler>();
        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler<MindbodySentinelDateHandler>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<IOptions<MindbodyOptions>>().Value;
            var options = new MindbodyPublicApiClientOptions
            {
                ApiKey = o.ApiKey,
                Timeout = TimeSpan.FromSeconds(8), // per attempt; the whole request is bounded by MindbodyGateway.Budget
                Retry = new RetryOptions { MaxRetries = 1 }, // writes turn retries off per call
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            };
            options.Logging = new LoggingOptions
            {
                LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
            };
            if (!string.IsNullOrWhiteSpace(o.BaseUrl))
                options.Server.Default.Production.BaseUrl = o.BaseUrl;
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MindbodyPublicApiClient(http, options);
        });

        services.AddSingleton<MindbodyGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}

using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>Studio bookings: the Mindbody SDK client and the services in front of it.</summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        // Mindbody:ApiKey / SiteId / Username / Password / BaseUrl. The host refuses to start when a required one is blank.
        services.AddOptions<MindbodyOptions>()
            .Bind(configuration.GetSection(MindbodyOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MindbodyOptions>, MindbodyOptionsValidator>());

        services.AddHttpContextAccessor();
        services.TryAddSingleton(TimeProvider.System);

        // The SDK's own named HttpClient (no timeout of its own: the SDK bounds each attempt, the gateway the request).
        services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
            .ConfigureHttpClient(static c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .SetHandlerLifetime(System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.TryAddSingleton(sp =>
        {
            var monitor = sp.GetRequiredService<IOptionsMonitor<MindbodyOptions>>();
            var settings = monitor.CurrentValue;
            var options = new MindbodyPublicApiClientOptions
            {
                // asked on every request, so a rotated key needs no restart
                ApiKeyProvider = _ => ValueTask.FromResult<string?>(monitor.CurrentValue.ApiKey),
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
                Timeout = TimeSpan.FromSeconds(8),          // per attempt; the gateway bounds the whole request
                Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) },
                // set explicitly so MINDBODY_PUBLIC_API_LOG can never switch body logging on; bodies carry personal data
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
            };
            // optional override, used verbatim as the API's base address
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl;

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName);
            return new MindbodyPublicApiClient(http, options);
        });

        services.AddSingleton<StudioTokenProvider>();
        services.AddScoped<StudioGateway>();
        services.AddScoped<StudioReference>();
        services.AddScoped<StudioCatalogService>();
        services.AddScoped<StudioClientService>();
        services.AddScoped<StudioBookingService>();
        return services;
    }
}

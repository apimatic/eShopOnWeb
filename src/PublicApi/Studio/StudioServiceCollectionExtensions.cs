using System;
using System.Net.Http;
using System.Threading;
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
    private const string HttpClientName = "Mindbody";

    /// <summary>Registers the Mindbody client and the studio services. Refuses to start without the Mindbody settings.</summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);

        // one long-lived HttpClient; options.Timeout bounds each attempt, so the client itself never times out
        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton(sp =>
        {
            var monitor = sp.GetRequiredService<IOptionsMonitor<MindbodySettings>>();
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);

            MindbodyPublicApiClientOptions Build(RetryOptions retry)
            {
                var options = new MindbodyPublicApiClientOptions
                {
                    // asked on every request, so a rotated key is picked up without a restart
                    ApiKeyProvider = _ => ValueTask.FromResult<string?>(
                        string.IsNullOrWhiteSpace(monitor.CurrentValue.ApiKey) ? null : monitor.CurrentValue.ApiKey),
                    Timeout = TimeSpan.FromSeconds(8),
                    Retry = retry,
                    TimeProvider = sp.GetRequiredService<TimeProvider>(),
                    // explicit, so MINDBODY_PUBLIC_API_LOG can never switch request bodies (personal data) on
                    Logging = new LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>(), LogRequestBody = false },
                };
                var baseUrl = monitor.CurrentValue.BaseUrl;
                if (!string.IsNullOrWhiteSpace(baseUrl))
                    options.Server.Default.Production.BaseUrl = baseUrl; // verbatim
                return options;
            }

            // reads may be resent once; writes are never resent by the SDK (an unknown outcome is settled by re-reading)
            return new MindbodyClients(
                new MindbodyPublicApiClient(http, Build(new RetryOptions { MaxRetries = 1 })),
                new MindbodyPublicApiClient(http, Build(RetryOptions.Disabled())));
        });

        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteClock>();
        services.AddScoped<StudioCatalogService>();
        services.AddScoped<StudioBookingService>();
        return services;
    }
}

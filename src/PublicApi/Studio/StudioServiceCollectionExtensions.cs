using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    private const string HttpClientName = "Mindbody";

    public static IServiceCollection AddStudio(this IServiceCollection services)
    {
        services.AddSingleton<IValidateOptions<MindbodyOptions>, MindbodyOptionsValidator>();
        services.AddOptions<MindbodyOptions>()
            .BindConfiguration(MindbodyOptions.SectionName)
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton(sp =>
        {
            var monitor = sp.GetRequiredService<IOptionsMonitor<MindbodyOptions>>();
            var current = monitor.CurrentValue;
            var options = new MindbodyPublicApiClientOptions
            {
                Environment = ServerEnvironment.Production,
                // Read on every request, so a rotated key reaches the next call once configuration reloads.
                ApiKeyProvider = _ => ValueTask.FromResult<string?>(monitor.CurrentValue.ApiKey),
                // Per attempt. A whole request is bounded by the budget in StudioService.
                Timeout = TimeSpan.FromSeconds(10),
                Retry = new RetryOptions { MaxRetries = 2 },
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
            };
            if (!string.IsNullOrWhiteSpace(current.BaseUrl))
                options.Server.Default.Production.BaseUrl = current.BaseUrl.Trim();
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MindbodyPublicApiClient(http, options);
        });

        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteClock>();
        services.AddScoped<StudioService>();
        return services;
    }
}

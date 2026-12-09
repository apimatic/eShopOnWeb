using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Settings read from the "Mindbody:" configuration section.
/// </summary>
public class MindbodyOptions
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override of the API base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }
}

public static class MindbodyServiceCollectionExtensions
{
    /// <summary>Total time one studio request may take, including every Mindbody call it makes.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

    public static IServiceCollection AddMindbodyStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodyOptions>()
            .Bind(configuration.GetSection(MindbodyOptions.SECTION))
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Mindbody:ApiKey is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.SiteId), "Mindbody:SiteId is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Username), "Mindbody:Username is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Password), "Mindbody:Password is not configured.")
            .ValidateOnStart();

        services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
            .ConfigureHttpClient(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                // the client is a singleton that lives for weeks: recycle pooled connections so DNS changes are picked up
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(sp =>
        {
            var monitor = sp.GetRequiredService<IOptionsMonitor<MindbodyOptions>>();
            var settings = monitor.CurrentValue;
            var options = new MindbodyPublicApiClientOptions
            {
                // the key is asked on every request, so a rotated key is picked up without a restart
                ApiKeyProvider = _ => new System.Threading.Tasks.ValueTask<string?>(monitor.CurrentValue.ApiKey),
                Timeout = TimeSpan.FromSeconds(10),
                Retry = new RetryOptions { MaxRetries = 2 },
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Default.Production.BaseUrl = settings.BaseUrl!;
            }
            options.Logging = new LoggingOptions
            {
                // explicit factory: bodies (client profile, password) are never logged, and the env var cannot arm body logging
                LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                LogRequestBody = false,
            };
            var http = sp.GetRequiredService<System.Net.Http.IHttpClientFactory>().CreateClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName);
            return new MindbodyPublicApiClient(http, options);
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<StudioService>();
        return services;
    }
}

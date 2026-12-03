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

/// <summary>The <c>Mindbody:</c> configuration section. Values come from user-secrets, environment or a vault, never from the repository.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override of the API's base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }
}

public static class StudioServiceCollectionExtensions
{
    public const string HttpClientName = "Mindbody";

    /// <summary>Per-request budget: one number for the whole call, enforced by <see cref="StudioBudget"/>.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(20);

    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Mindbody:ApiKey is not configured (set it via user-secrets, environment or your secret store).")
            .Validate(s => !string.IsNullOrWhiteSpace(s.SiteId) && int.TryParse(s.SiteId, out _), "Mindbody:SiteId is not configured or is not a number.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Username), "Mindbody:Username is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Password), "Mindbody:Password is not configured.")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        // Built once, when first resolved; a rotated secret needs a restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MindbodySettings>>().Value;
            var options = new MindbodyPublicApiClientOptions
            {
                ApiKey = settings.ApiKey,
                Timeout = TimeSpan.FromSeconds(6),            // per attempt
                Retry = new RetryOptions { MaxRetries = 2 },
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,                     // bodies carry personal data
                },
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Default.Production.BaseUrl = settings.BaseUrl;
            }
            return new MindbodyPublicApiClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName), options);
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<SiteClock>();
        services.AddSingleton<MindbodyStudio>();
        services.AddScoped<StudioClaims>();
        services.AddScoped<StudioService>();
        return services;
    }
}

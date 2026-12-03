using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Bound from the <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public static class MindbodyServiceCollectionExtensions
{
    private const string HttpClientName = "Mindbody";

    public static IServiceCollection AddMindbodyStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SECTION))
            .Validate(s => Missing(s) == null,
                "Mindbody settings are incomplete: set Mindbody:ApiKey, Mindbody:SiteId, Mindbody:Username and Mindbody:Password (user-secrets or configuration).")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        // Built once, when first resolved; a rotated secret needs a restart.
        services.AddSingleton(sp =>
        {
            var s = sp.GetRequiredService<IOptions<MindbodySettings>>().Value;
            var options = new MindbodyPublicApiClientOptions
            {
                ApiKey = s.ApiKey,
                Timeout = TimeSpan.FromSeconds(8), // per attempt; the whole call is bounded by StudioService
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                }
            };
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                options.Server.Default.Production.BaseUrl = s.BaseUrl;
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MindbodyPublicApiClient(http, options);
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteInfoCache>();
        services.AddScoped<StudioService>();
        return services;
    }

    private static string? Missing(MindbodySettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) return "ApiKey";
        if (string.IsNullOrWhiteSpace(s.SiteId)) return "SiteId";
        if (string.IsNullOrWhiteSpace(s.Username)) return "Username";
        if (string.IsNullOrWhiteSpace(s.Password)) return "Password";
        return null;
    }
}

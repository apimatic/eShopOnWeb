using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Configuration;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Bound from the <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Mindbody:ApiKey is missing or blank")
            .Validate(s => !string.IsNullOrWhiteSpace(s.SiteId), "Mindbody:SiteId is missing or blank")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Username), "Mindbody:Username is missing or blank")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Password), "Mindbody:Password is missing or blank")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _),
                "Mindbody:BaseUrl must be an absolute URL when set")
            .ValidateOnStart();

        services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
            .ConfigureHttpClient(static c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan);
        // Built once when first resolved; a rotated secret takes effect on restart.
        services.AddSingleton<MindbodyPublicApiClient>(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MindbodySettings>>().Value;
            var options = new MindbodyPublicApiClientOptions
            {
                ApiKey = settings.ApiKey,
                Timeout = TimeSpan.FromSeconds(10),
                Retry = new MindbodyPublicApi.Core.Configuration.RetryOptions { MaxRetries = 1 },
                Logging = new MindbodyPublicApi.Core.Configuration.LoggingOptions
                {
                    LogRequestBody = false,
                    LoggerFactory = sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()
                },
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Default.Production.BaseUrl = settings.BaseUrl!;
            }
            return new MindbodyPublicApiClient(
                sp.GetRequiredService<System.Net.Http.IHttpClientFactory>().CreateClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName),
                options);
        });
        services.AddSingleton<StaffTokenProvider>();
        services.AddScoped<StudioService>();
        return services;
    }
}

using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Bound from the <c>Mindbody:</c> configuration section. No value is ever stored in the repository.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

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
            .Bind(configuration.GetSection(MindbodySettings.SECTION))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Mindbody:ApiKey is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.SiteId), "Mindbody:SiteId is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Username), "Mindbody:Username is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Password), "Mindbody:Password is not configured.")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _),
                "Mindbody:BaseUrl must be an absolute URL when set.")
            .ValidateOnStart();

        services.AddMindbodyPublicApiClient(options =>
            {
                var settings = new MindbodySettings();
                configuration.GetSection(MindbodySettings.SECTION).Bind(settings);
                // The API key is read through a provider on every request, so a rotated key needs no restart.
                options.ApiKeyProvider = _ => new System.Threading.Tasks.ValueTask<string?>(
                    configuration[$"{MindbodySettings.SECTION}:ApiKey"]);
                options.Environment = ServerEnvironment.Production;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl;   // verbatim
                options.Timeout = TimeSpan.FromSeconds(10);                         // per attempt
                options.Retry = new RetryOptions { MaxRetries = 2 };                // reads; writes pass MaxRetries = 0
                // AddMindbodyPublicApiClient fills LoggerFactory from the container, so MINDBODY_PUBLIC_API_LOG=trace
                // is ignored; bodies (client details, the Mindbody password) are never logged.
                options.Logging = new LoggingOptions { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddMemoryCache();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioReference>();
        services.AddScoped<StudioService>();
        return services;
    }
}

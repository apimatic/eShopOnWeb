using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Settings bound from the <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";
    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? BaseUrl { get; set; }
}

public static class StudioSetup
{
    /// <summary>The total time one studio request may take, including claim waits and provider calls.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);

    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MindbodySettings.SECTION);

        // Fail fast: validated when the host starts (before it serves a request), not on the first call. A blank part is as
        // bad as a missing one. The values are read when the host is built, so every configuration source is in.
        services.AddOptions<MindbodySettings>()
            .Bind(section)
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), $"{MindbodySettings.SECTION}:ApiKey is not configured. Set it with user-secrets or an environment variable.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.SiteId) && int.TryParse(s.SiteId, out _), $"{MindbodySettings.SECTION}:SiteId is not configured (it must be a number).")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Username), $"{MindbodySettings.SECTION}:Username is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Password), $"{MindbodySettings.SECTION}:Password is not configured.")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _), $"{MindbodySettings.SECTION}:BaseUrl must be an absolute URL when set.")
            .ValidateOnStart();

        // The SDK client is a singleton and captures its options once; the API key is read through a provider on
        // every request so a rotated key is picked up without a restart.
        services.AddMindbodyPublicApiClient(options =>
        {
            options.ApiKeyProvider = _ => new ValueTask<string?>(configuration[$"{MindbodySettings.SECTION}:ApiKey"]);
            options.Timeout = TimeSpan.FromSeconds(8); // per attempt; the whole request is bounded by RequestBudget
            options.Retry = new RetryOptions { MaxRetries = 1 };
            var baseUrl = configuration[$"{MindbodySettings.SECTION}:BaseUrl"];
            if (!string.IsNullOrWhiteSpace(baseUrl))
                options.Server.Default.Production.BaseUrl = baseUrl;
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<StudioTokenProvider>();
        services.AddSingleton<StudioGateway>();
        services.AddScoped<StudioCatalogService>();
        services.AddScoped<StudioBookingService>();
        return services;
    }
}

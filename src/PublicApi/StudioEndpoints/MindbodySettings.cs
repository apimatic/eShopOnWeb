using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section. No value is ever hard-coded.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional. When set it replaces the public API address verbatim.</summary>
    public string? BaseUrl { get; set; }
}

public static class StudioRegistration
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SECTION))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Mindbody:ApiKey is not configured")
            .Validate(s => !string.IsNullOrWhiteSpace(s.SiteId), "Mindbody:SiteId is not configured")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Username), "Mindbody:Username is not configured")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Password), "Mindbody:Password is not configured")
            .ValidateOnStart();

        services.AddMindbodyPublicApiClient(options =>
            {
                // Built once, when the client is first resolved; a rotated API key needs a restart.
                var s = configuration.GetSection(MindbodySettings.SECTION).Get<MindbodySettings>() ?? new MindbodySettings();
                options.ApiKey = s.ApiKey;
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded by StudioService
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                {
                    options.Server.Default.Production.BaseUrl = s.BaseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<StaffTokenService>();
        services.AddSingleton<Converge>();
        services.AddSingleton<SiteFacts>();
        services.AddSingleton<StudioService>();
        return services;
    }
}

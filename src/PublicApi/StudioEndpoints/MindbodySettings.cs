using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MindbodyPublicApi;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.Options;
using System.Net.Http;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Bound from the "Mindbody" configuration section.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override of the API's base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    public IEnumerable<string> Problems()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) yield return $"{SECTION}:ApiKey is not configured";
        if (string.IsNullOrWhiteSpace(SiteId)) yield return $"{SECTION}:SiteId is not configured";
        if (string.IsNullOrWhiteSpace(Username)) yield return $"{SECTION}:Username is not configured";
        if (string.IsNullOrWhiteSpace(Password)) yield return $"{SECTION}:Password is not configured";
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            yield return $"{SECTION}:BaseUrl is not an absolute URI";
    }
}

public static class MindbodyServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SECTION))
            .Validate(s => !System.Linq.Enumerable.Any(s.Problems()),
                "Mindbody settings are missing or invalid (need Mindbody:ApiKey, SiteId, Username, Password).")
            .ValidateOnStart();

        // Registered as a singleton: options are captured when the client is first resolved.
        services.AddMindbodyPublicApiClient(options =>
            {
                var s = configuration.GetSection(MindbodySettings.SECTION).Get<MindbodySettings>() ?? new MindbodySettings();
                options.ApiKey = s.ApiKey;
                options.Timeout = TimeSpan.FromSeconds(12); // per attempt; whole call is bounded by StudioService. Request bodies are never logged (LogRequestBody defaults to off).
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                    options.Server.Default.Production.BaseUrl = s.BaseUrl;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<Converge>();
        services.AddSingleton<StudioService>();
        return services;
    }
}

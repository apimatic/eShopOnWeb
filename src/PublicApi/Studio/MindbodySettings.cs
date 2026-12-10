using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MindbodyPublicApi;
using MindbodyPublicApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override of the API's base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    public void Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SECTION}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(SiteId)) missing.Add($"{SECTION}:{nameof(SiteId)}");
        if (string.IsNullOrWhiteSpace(Username)) missing.Add($"{SECTION}:{nameof(Username)}");
        if (string.IsNullOrWhiteSpace(Password)) missing.Add($"{SECTION}:{nameof(Password)}");
        if (missing.Count > 0)
            throw new InvalidOperationException(
                "Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them with user-secrets or environment variables before starting the app.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException($"{SECTION}:{nameof(BaseUrl)} must be an absolute http(s) URL when set.");
    }
}

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Mindbody SDK client and the studio services. Throws at startup when a credential is missing or blank.
    /// The options are captured once, when the singleton client is first resolved: a rotated API key or base URL needs a restart.
    /// The staff password is re-read from configuration on every token issue.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MindbodySettings.SECTION).Get<MindbodySettings>() ?? new MindbodySettings();
        settings.Validate();

        services.Configure<MindbodySettings>(configuration.GetSection(MindbodySettings.SECTION));

        services.AddMindbodyPublicApiClient(options =>
            {
                options.ApiKey = settings.ApiKey;
                options.Timeout = TimeSpan.FromSeconds(5); // per attempt; the endpoint budget bounds the whole call
                // bodies carry personal data and the staff password: never logged
                options.Logging = new MindbodyPublicApi.Core.Configuration.LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl!;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioCatalog>();
        services.AddScoped<StudioService>();
        return services;
    }
}

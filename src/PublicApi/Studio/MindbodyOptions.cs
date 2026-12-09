using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded or kept in the repository.</summary>
public class MindbodyOptions
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (so the host refuses to start) when a setting is missing, blank or malformed.</summary>
    public void Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(SiteId)) missing.Add($"{SectionName}:SiteId");
        if (string.IsNullOrWhiteSpace(Username)) missing.Add($"{SectionName}:Username");
        if (string.IsNullOrWhiteSpace(Password)) missing.Add($"{SectionName}:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them with user-secrets or the environment.");
        }

        if (!int.TryParse(SiteId, out _))
            throw new InvalidOperationException($"{SectionName}:SiteId must be a number.");

        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute URL when it is set.");
    }
}

public static class MindbodyServiceCollectionExtensions
{
    /// <summary>
    /// Binds and validates the settings (refusing to start on a missing one), registers the SDK client once as a
    /// singleton, and registers the studio services. A rotated secret needs a process restart.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new MindbodyOptions();
        configuration.GetSection(MindbodyOptions.SectionName).Bind(settings);
        settings.Validate();

        services.AddSingleton(settings);

        services.AddMindbodyPublicApiClient(options =>
        {
            options.ApiKey = settings.ApiKey;
            // The mobile app resends after a silence; each attempt is bounded, and every request is
            // additionally bounded as a whole by the budget in StudioService.
            options.Timeout = TimeSpan.FromSeconds(8);
            options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(500) };
            // Explicit so MINDBODY_PUBLIC_API_LOG can never switch request-body logging on (bodies carry personal data).
            options.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl;
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            // The client is a singleton that runs for weeks: recycle connections so DNS changes are picked up.
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<StudioGateway>();
        services.AddScoped<StudioClaims>();
        services.AddScoped<StudioService>();
        return services;
    }
}

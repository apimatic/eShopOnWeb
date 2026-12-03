using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }
}

public static class MindbodyServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout of the SDK; the caller's total budget is enforced separately (<see cref="StudioBudget"/>).</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .Validate(s => Missing(s).Count == 0,
                "Mindbody settings are missing or blank. Set Mindbody:ApiKey, Mindbody:SiteId, Mindbody:Username and Mindbody:Password (user-secrets, environment or your secret store).")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _),
                "Mindbody:BaseUrl must be an absolute URL when it is set.")
            .ValidateOnStart();

        // Credentials are read from configuration on every use, so a rotated secret reaches the next call when the
        // configuration source reloads. SiteId and BaseUrl are captured when the client is first resolved.
        services.AddMindbodyPublicApiClient(options =>
        {
            options.ApiKeyProvider = _ => new System.Threading.Tasks.ValueTask<string?>(
                configuration[$"{MindbodySettings.SectionName}:ApiKey"]);
            options.Timeout = AttemptTimeout;
            options.Retry = new RetryOptions { MaxRetries = 2 };
            options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
            var baseUrl = configuration[$"{MindbodySettings.SectionName}:BaseUrl"];
            if (!string.IsNullOrWhiteSpace(baseUrl))
            {
                options.Server.Default.Production.BaseUrl = baseUrl;
            }
        });

        services.AddSingleton<StaffTokenService>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioSiteCache>();
        services.AddScoped<StudioService>();
        return services;
    }

    public static List<string> Missing(MindbodySettings s)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(s.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(s.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(s.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(s.Password)) missing.Add("Mindbody:Password");
        return missing;
    }
}

/// <summary>Total time a shopper's request may take, across every Mindbody call it makes.</summary>
public static class StudioBudget
{
    public static readonly TimeSpan Total = TimeSpan.FromSeconds(25);
}

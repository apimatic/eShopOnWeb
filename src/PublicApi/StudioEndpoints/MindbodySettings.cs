using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded; the secrets come from user-secrets / environment.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override, used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }
}

public static class MindbodyRegistration
{
    /// <summary>Total time one endpoint call may take, all Mindbody calls of the request included.</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(25);

    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MindbodySettings.SectionName).Get<MindbodySettings>() ?? new MindbodySettings();

        // Fail fast: every part of the credential is checked on its own (a blank part is not a missing one).
        foreach (var (key, value) in new[]
        {
            ("Mindbody:ApiKey", settings.ApiKey), ("Mindbody:SiteId", settings.SiteId),
            ("Mindbody:Username", settings.Username), ("Mindbody:Password", settings.Password),
        })
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"Configuration value '{key}' is missing or blank.");
        }
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) && !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Configuration value 'Mindbody:BaseUrl' must be an absolute URL when set.");

        services.AddSingleton(Options.Create(settings));
        services.AddMindbodyPublicApiClient(options =>
        {
            options.ApiKey = settings.ApiKey;                 // explicit: the SDK's own environment fallback never supplies it
            options.Environment = ServerEnvironment.Production;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Production.BaseUrl = settings.BaseUrl;   // verbatim
            options.Timeout = TimeSpan.FromSeconds(8);        // per attempt; the 25 s CallBudget bounds the whole call
            options.Retry = new RetryOptions { MaxRetries = 1 };
            options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<StudioGateway>();
        services.AddSingleton<SiteClock>();
        services.AddScoped<StudioService>();
        return services;
    }
}

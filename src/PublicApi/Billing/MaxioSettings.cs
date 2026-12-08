using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio:" configuration section. No values are hard-coded.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var s = new MaxioSettings();
        configuration.GetSection(SectionName).Bind(s);
        // Fallback to the sandbox environment variables when the config keys are empty.
        s.ApiKey = Pick(s.ApiKey, "MAXIO_API_KEY");
        s.Subdomain = Pick(s.Subdomain, "MAXIO_SITE_SUBDOMAIN");
        s.Environment = Pick(s.Environment, "MAXIO_ENVIRONMENT");
        return s;
    }

    private static string? Pick(string? configured, string envVar) =>
        string.IsNullOrWhiteSpace(configured) ? System.Environment.GetEnvironmentVariable(envVar) : configured;

    /// <summary>Fail fast: the host refuses to start when a setting is missing or blank.</summary>
    public ServerEnvironment Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured (user-secrets or MAXIO_API_KEY).");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (user-secrets or MAXIO_SITE_SUBDOMAIN).");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (user-secrets or MAXIO_ENVIRONMENT).");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when set.");
        return Environment.Trim().ToLowerInvariant() switch
        {
            "us" => ServerEnvironment.Us,
            "eu" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.")
        };
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration);
        var environment = settings.Validate();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
            }
            options.Timeout = TimeSpan.FromSeconds(10); // per attempt
            options.Retry = new RetryOptions { MaxRetries = 2 };
            options.Logging = new LoggingOptions { LogRequestBody = false };
        });

        services.AddScoped<BillingService>();
        return services;
    }
}

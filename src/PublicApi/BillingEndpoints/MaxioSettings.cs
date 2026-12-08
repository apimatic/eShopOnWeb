using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Bound from the "Maxio:" configuration section. No values live in the repository.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}

public static class MaxioRegistration
{
    // Per-attempt timeout; the endpoint-level budget (BillingService) bounds the whole call.
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        // Fail fast: refuse to start when a part of the credential/configuration is missing or blank.
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured (set it via user-secrets or environment).");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (set it via user-secrets or environment).");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (set it via user-secrets or environment).");

        var isEu = settings.Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase);
        if (!isEu && !settings.Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) && !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when set.");

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = AttemptTimeout;
            options.Environment = isEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl!;
            if (isEu)
            {
                if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
                else options.Server.Production.Eu.Site = settings.Subdomain!;
            }
            else
            {
                if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
                else options.Server.Production.Us.Site = settings.Subdomain!;
            }
            options.Logging = new LoggingOptions { LoggerFactory = null, LogRequestBody = false };
        });

        services.AddScoped<BillingService>();
        return services;
    }
}

using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Settings bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override; used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client and billing service. Throws at startup when a required
    /// setting is missing or blank, so the host refuses to start rather than failing on first call.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        foreach (var (key, value) in new[]
        {
            ("Maxio:ApiKey", settings.ApiKey),
            ("Maxio:Subdomain", settings.Subdomain),
            ("Maxio:Environment", settings.Environment),
        })
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidOperationException(
                    $"{key} is not configured. Set it via user-secrets or the environment before starting the app.");
            }
        }

        var environment = settings.Environment!.Trim().ToUpperInvariant() switch
        {
            "US" => ServerEnvironment.Us,
            "EU" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'."),
        };
        var isUs = environment == ServerEnvironment.Us;
        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            // Per-attempt bound; the whole call is bounded by MaxioBillingService.
            options.Timeout = TimeSpan.FromSeconds(15);
            if (isUs)
            {
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
            }
            else
            {
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
                if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
            }
        });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}

using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The Maxio settings, read from the "Maxio:" configuration section (user-secrets / environment). Nothing is hard-coded.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio SDK client (built once, singleton) and the billing service.
    /// The host refuses to start when a required setting is missing or blank.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or the environment before starting the app.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it via user-secrets or the environment before starting the app.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured. Set it via user-secrets or the environment before starting the app.");

        var environmentName = settings.Environment.Trim();
        ServerEnvironment environment;
        if (string.Equals(environmentName, "US", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Us;
        else if (string.Equals(environmentName, "EU", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Eu;
        else throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.");

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(10);
            options.Server.Production.Us.Site = settings.Subdomain;
            options.Server.Production.Eu.Site = settings.Subdomain;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Used verbatim as the API's base address.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
        });
        services.AddScoped<MaxioBillingService>();
        return services;
    }
}

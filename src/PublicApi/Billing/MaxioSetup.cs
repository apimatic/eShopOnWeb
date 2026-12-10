using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Settings read from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}

public static class MaxioSetup
{
    /// <summary>
    /// Binds and validates the Maxio settings (the host refuses to start when one is missing),
    /// then registers the SDK client as a singleton plus the billing service.
    /// The options are captured once, when the client is first resolved: a rotated key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (expected US or EU).");

        var useEu = settings.Environment.Trim().ToUpperInvariant() switch
        {
            "US" => false,
            "EU" => true,
            _ => throw new InvalidOperationException("Maxio:Environment must be US or EU.")
        };
        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded in BillingService
            if (useEu)
            {
                options.Environment = ServerEnvironment.Eu;
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
            }
            else
            {
                options.Environment = ServerEnvironment.Us;
                options.Server.Production.Us.Site = settings.Subdomain!;
                if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<BillingService>();
        return services;
    }
}

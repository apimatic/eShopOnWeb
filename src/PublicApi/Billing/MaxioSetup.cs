using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Logging;
using System.Net.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Maxio settings, bound from the <c>Maxio:</c> configuration section.</summary>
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
    /// Binds the Maxio settings, refuses to start when one is missing, and registers the SDK client
    /// plus the billing service. Values come from configuration only (user-secrets or environment).
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or the Maxio__ApiKey environment variable.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain) && string.IsNullOrWhiteSpace(settings.BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set). Set it with user-secrets or the Maxio__Subdomain environment variable.");

        ServerEnvironment environment = ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(settings.Environment))
        {
            var name = settings.Environment.Trim();
            if (string.Equals(name, "US", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Us;
            else if (string.Equals(name, "EU", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Eu;
            else throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.");
        }

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(15); // per attempt; the whole call is bounded in BillingService
            options.Logging = options.Logging with { LogRequestBody = false };

            var production = options.Server.Production;
            if (!string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                production.Us.Site = settings.Subdomain!;
                production.Eu.Site = settings.Subdomain!;
            }
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Used verbatim as the API base address.
                production.Us.BaseUrl = settings.BaseUrl!;
                production.Eu.BaseUrl = settings.BaseUrl!;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<BillingService>();
        return services;
    }
}

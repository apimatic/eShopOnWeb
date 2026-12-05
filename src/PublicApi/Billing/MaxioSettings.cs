using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The <c>Maxio:</c> configuration section. No value is hard-coded; secrets come from user-secrets
/// or the deployment's configuration providers.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional override. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Validates the <c>Maxio:</c> settings (the host refuses to start when one is missing) and registers the
    /// Maxio client and the billing services.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (expected US or EU).");

        var environment = settings.Environment.Trim().ToUpperInvariant() switch
        {
            "US" => ServerEnvironment.Us,
            "EU" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("Maxio:Environment must be US or EU.")
        };

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl)
            && !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when it is set.");

        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.Environment = environment;
                options.Timeout = TimeSpan.FromSeconds(30); // per attempt; the whole call is bounded in MaxioCaller
                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey!,
                    Password = "x" // the documented constant password for API-key auth
                };

                options.Server.Production.Us.Site = settings.Subdomain!;
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<MaxioCaller>();
        services.AddScoped<BillingClaims>();
        services.AddScoped<PlanCatalog>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<PlanAdminService>();
        return services;
    }
}

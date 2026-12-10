using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Settings of the Maxio billing integration, read from the "Maxio:" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    public ServerEnvironment ResolveEnvironment() =>
        string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Eu : ServerEnvironment.Us;

    /// <summary>Throws (naming the key, never the value) when a required setting is missing or invalid.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException($"{SECTION}:ApiKey is not configured. Set it with user-secrets or the environment before starting the app.");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException($"{SECTION}:Subdomain is not configured (it is required unless {SECTION}:BaseUrl is set).");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException($"{SECTION}:Environment is not configured.");
        var env = Environment.Trim();
        if (!string.Equals(env, "US", StringComparison.OrdinalIgnoreCase) && !string.Equals(env, "EU", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{SECTION}:Environment must be US or EU.");
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Registers the Maxio client (a long-lived singleton) and the billing service. Fails fast on bad settings.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = settings.ResolveEnvironment();
            options.Timeout = TimeSpan.FromSeconds(15); // per attempt; the endpoints add a 90 s total budget
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                var baseUrl = settings.BaseUrl.Trim();
                if (options.Environment == ServerEnvironment.Eu) options.Server.Production.Eu.BaseUrl = baseUrl;
                else options.Server.Production.Us.BaseUrl = baseUrl;
            }
            else if (options.Environment == ServerEnvironment.Eu) options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            else options.Server.Production.Us.Site = settings.Subdomain!.Trim();
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddScoped<BillingService>();
        return services;
    }
}

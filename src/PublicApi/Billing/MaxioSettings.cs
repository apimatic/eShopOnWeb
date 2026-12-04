using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional override; used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (naming the key, never the value) when required settings are missing.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or configuration before starting the app.");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it via user-secrets or configuration before starting the app.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl is not an absolute URL.");
        if (!string.IsNullOrWhiteSpace(Environment) && ParseEnvironment() is null)
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
    }

    public ServerEnvironment? ParseEnvironment()
    {
        if (string.IsNullOrWhiteSpace(Environment)) return ServerEnvironment.Us;
        if (string.Equals(Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Us;
        if (string.Equals(Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Eu;
        return null;
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate(); // refuse to start with missing/blank settings

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = settings.ParseEnvironment() ?? ServerEnvironment.Us;
            options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the total is bounded in MaxioBillingService
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            if (!string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                options.Server.Production.Us.Site = settings.Subdomain;
                options.Server.Production.Eu.Site = settings.Subdomain;
            }
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<BillingClaimStore>();
        services.AddScoped<MaxioBillingService>();
        return services;
    }
}

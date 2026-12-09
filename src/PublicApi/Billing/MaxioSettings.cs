using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio settings, bound from the "Maxio:" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>Refuses to start the host when a required setting is missing.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured (set it with user-secrets or the environment).");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (set it with user-secrets or the environment).");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (set it with user-secrets or the environment).");
        if (!IsUs && !IsEu)
            throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.");
    }

    private bool IsUs => string.Equals(Environment?.Trim(), "US", StringComparison.OrdinalIgnoreCase);
    private bool IsEu => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);

    public void Apply(MaxioAdvancedBillingClientOptions options)
    {
        options.BasicAuth = new BasicAuthCredentials { Username = ApiKey!, Password = "x" };
        options.Timeout = TimeSpan.FromSeconds(30);
        var baseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? null : BaseUrl;
        if (IsEu)
        {
            options.Environment = ServerEnvironment.Eu;
            options.Server.Production.Eu.Site = Subdomain!.Trim();
            if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
        }
        else
        {
            options.Environment = ServerEnvironment.Us;
            options.Server.Production.Us.Site = Subdomain!.Trim();
            if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
        }
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();

        services.AddMaxioAdvancedBillingClient(settings.Apply)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddScoped<ClaimStore>();
        services.AddScoped<MaxioBillingService>();
        return services;
    }
}

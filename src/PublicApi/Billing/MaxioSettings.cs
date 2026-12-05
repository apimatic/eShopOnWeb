using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The `Maxio:` configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public ServerEnvironment ResolveEnvironment() =>
        string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Eu : ServerEnvironment.Us;

    /// <summary>Refuses to start on a missing or blank part; names the key, never a value.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set).");
        if (string.IsNullOrWhiteSpace(Environment)
            || !(string.Equals(Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Maxio:Environment is not configured or is not US/EU.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !BaseUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) address.");
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.Environment = settings.ResolveEnvironment();
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(20); // per attempt; a whole request is bounded by BillingService
                if (!string.IsNullOrWhiteSpace(settings.Subdomain))
                {
                    options.Server.Production.Us.Site = settings.Subdomain.Trim();
                    options.Server.Production.Eu.Site = settings.Subdomain.Trim();
                }
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // verbatim, instead of a base address derived from the subdomain
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<BillingService>();
        return services;
    }
}

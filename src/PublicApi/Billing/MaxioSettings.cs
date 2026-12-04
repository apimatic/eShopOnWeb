using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The <c>Maxio:</c> configuration section. Nothing here has a hard-coded value.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var settings = configuration.GetSection(SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        // Names only, never values: the operator needs to know which key to set.
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured (set it with dotnet user-secrets or your secret store).");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (set it with dotnet user-secrets or your secret store).");
        if (!string.IsNullOrWhiteSpace(settings.Environment) && !TryParseEnvironment(settings.Environment, out _))
            throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) && !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when it is set.");

        return settings;
    }

    private static bool TryParseEnvironment(string value, out bool eu)
    {
        eu = false;
        if (value.Trim().Equals("US", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase)) { eu = true; return true; }
        return false;
    }

    public static void AddMaxioBilling(IServiceCollection services, IConfiguration configuration)
    {
        // Fails the host start (rather than the first request) when a required setting is missing.
        var settings = Load(configuration);
        TryParseEnvironment(settings.Environment ?? "US", out var eu);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Environment = eu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole request is bounded in MaxioBillingService
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });
    }
}

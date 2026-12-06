using System;
using System.Collections.Generic;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override: when set it is the API base address, verbatim.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the keys that are missing or invalid. Never includes values.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add($"{SECTION}:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            problems.Add($"{SECTION}:Subdomain is not configured (required unless {SECTION}:BaseUrl is set)");
        if (!string.Equals(Environment?.Trim(), "us", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Environment?.Trim(), "eu", StringComparison.OrdinalIgnoreCase))
            problems.Add($"{SECTION}:Environment must be 'us' or 'eu'");
        return problems;
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio SDK client (singleton) and the billing service. The host refuses to
    /// start when a setting is missing. Options are built once, at first resolve, so a rotated
    /// key needs a process restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        var problems = settings.Problems();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException("Maxio billing is not configured: " + string.Join("; ", problems) +
                ". Set them with user-secrets or environment variables (Maxio__ApiKey, ...).");
        }

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var eu = string.Equals(settings.Environment!.Trim(), "eu", StringComparison.OrdinalIgnoreCase);
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the call budget is in MaxioBillingService
                if (eu)
                {
                    options.Environment = ServerEnvironment.Eu;
                    options.Server.Production.Eu.Site = settings.Subdomain?.Trim() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
                else
                {
                    options.Environment = ServerEnvironment.Us;
                    options.Server.Production.Us.Site = settings.Subdomain?.Trim() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}

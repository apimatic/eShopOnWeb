using System;
using System.Collections.Generic;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio" configuration section (Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment, Maxio:BaseUrl).</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public ServerEnvironment ParseEnvironment() =>
        string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Eu : ServerEnvironment.Us;

    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add("Maxio:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            problems.Add("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set)");
        if (string.IsNullOrWhiteSpace(Environment)
            || !(string.Equals(Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase)))
            problems.Add("Maxio:Environment must be 'US' or 'EU'");
        return problems;
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Binds Maxio settings, fails host start-up when they are unusable and registers the SDK client + billing service.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => s.Validate().Count == 0, "Maxio settings are invalid. Set Maxio:ApiKey, Maxio:Subdomain and Maxio:Environment (US|EU).")
            .ValidateOnStart();

        // Fail fast with the names of the missing keys (never their values).
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        var problems = settings.Validate();
        if (problems.Count > 0)
            throw new InvalidOperationException("Maxio configuration problem(s): " + string.Join("; ", problems));

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = settings.ParseEnvironment();
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(30);
            if (!string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                options.Server.Production.Us.Site = settings.Subdomain.Trim();
                options.Server.Production.Eu.Site = settings.Subdomain.Trim();
            }
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Used verbatim, instead of deriving a host from the subdomain.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl.Trim();
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<BillingService>();
        return services;
    }
}

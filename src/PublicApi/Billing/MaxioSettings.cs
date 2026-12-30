using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The <c>Maxio:</c> configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public bool IsEu => string.Equals(Environment?.Trim(), "eu", StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns the names of the settings that are missing or invalid.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add("Maxio:ApiKey");
        if (string.IsNullOrWhiteSpace(Subdomain)) problems.Add("Maxio:Subdomain");
        if (string.IsNullOrWhiteSpace(Environment)) problems.Add("Maxio:Environment");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            problems.Add("Maxio:BaseUrl (must be an absolute URL)");
        return problems;
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client and the billing service. Refuses to start when a required setting is missing.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        var problems = settings.Problems();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "Maxio is not configured. Set these settings (user-secrets, environment or secret store) before starting: "
                + string.Join(", ", problems));
        }

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(20); // per attempt; BillingService bounds the whole call
            options.Logging = new MaxioAdvancedBilling.Core.Configuration.LoggingOptions { LogRequestBody = false };
            if (settings.IsEu)
            {
                options.Environment = ServerEnvironment.Eu;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
                else options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            }
            else
            {
                options.Environment = ServerEnvironment.Us;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                else options.Server.Production.Us.Site = settings.Subdomain!.Trim();
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<Turns>();
        services.AddSingleton<BillingService>();
        return services;
    }
}

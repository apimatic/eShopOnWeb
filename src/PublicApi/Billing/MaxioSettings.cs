using System;
using System.Collections.Generic;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    public static IEnumerable<string> Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) yield return "Maxio:ApiKey is not configured.";
        if (string.IsNullOrWhiteSpace(s.Subdomain) && string.IsNullOrWhiteSpace(s.BaseUrl))
            yield return "Maxio:Subdomain is not configured.";
        if (!string.Equals(s.Environment?.Trim(), "us", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(s.Environment?.Trim(), "eu", StringComparison.OrdinalIgnoreCase))
            yield return "Maxio:Environment must be 'US' or 'EU'.";
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
            yield return "Maxio:BaseUrl is not an absolute URL.";
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => System.Linq.Enumerable.Count(MaxioSettings.Validate(s)) == 0,
                "Maxio settings are missing or invalid (need Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment).")
            .ValidateOnStart();

        // The SDK's DI helper builds the options once, when the client is first resolved; a rotated
        // secret therefore needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = new MaxioSettings();
                configuration.GetSection(MaxioSettings.SectionName).Bind(s);
                var errors = string.Join(" ", MaxioSettings.Validate(s));
                if (errors.Length > 0) throw new InvalidOperationException(errors);

                var eu = string.Equals(s.Environment!.Trim(), "eu", StringComparison.OrdinalIgnoreCase);
                options.Environment = eu ? ServerEnvironment.Eu : ServerEnvironment.Us;
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(30);
                if (!string.IsNullOrWhiteSpace(s.Subdomain))
                {
                    options.Server.Production.Us.Site = s.Subdomain!;
                    options.Server.Production.Eu.Site = s.Subdomain!;
                }
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = s.BaseUrl!;
                    options.Server.Production.Eu.BaseUrl = s.BaseUrl!;
                }
                // never log request bodies; assign factory explicitly so MAXIO_ADVANCED_BILLING_LOG cannot arm it
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<Converge>();
        services.AddScoped<BillingService>();
        return services;
    }
}

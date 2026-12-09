using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public ServerEnvironment ParseEnvironment() =>
        string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Eu : ServerEnvironment.Us;
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is not configured (set it via user-secrets or your secret store).")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain), "Maxio:Subdomain is not configured (set it via user-secrets or your secret store).")
            .Validate(s => string.IsNullOrWhiteSpace(s.Environment)
                           || s.Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase)
                           || s.Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase),
                "Maxio:Environment must be US or EU.")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _),
                "Maxio:BaseUrl must be an absolute URL when set.")
            .ValidateOnStart();

        // Options are built once, when the client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                var env = s.ParseEnvironment();
                options.Environment = env;
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!.Trim(), Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt
                var site = s.Subdomain!.Trim();
                var baseUrl = string.IsNullOrWhiteSpace(s.BaseUrl) ? null : s.BaseUrl.Trim();
                if (env == ServerEnvironment.Eu)
                {
                    options.Server.Production.Eu.Site = site;
                    if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
                }
                else
                {
                    options.Server.Production.Us.Site = site;
                    if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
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

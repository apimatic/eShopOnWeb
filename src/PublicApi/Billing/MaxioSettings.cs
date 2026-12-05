using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The Maxio: configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public bool UseUs => "us".Equals(Environment?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Throws (so the host refuses to start) when a required part is missing. Never echoes values.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (expected Us or Eu).");
        if (!UseUs && !"eu".Equals(Environment.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be Us or Eu.");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (or set Maxio:BaseUrl).");
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(15); // per attempt
                options.Environment = settings.UseUs ? ServerEnvironment.Us : ServerEnvironment.Eu;
                var site = string.IsNullOrWhiteSpace(settings.Subdomain) ? null : settings.Subdomain.Trim();
                var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl;
                if (settings.UseUs)
                {
                    if (site != null) options.Server.Production.Us.Site = site;
                    if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
                }
                else
                {
                    if (site != null) options.Server.Production.Eu.Site = site;
                    if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<BillingClaimStore>();
        services.AddScoped<MaxioBillingService>();
        return services;
    }
}

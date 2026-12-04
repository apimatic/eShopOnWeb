using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio settings, read from the "Maxio:" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public static MaxioSettings Read(IConfiguration configuration) => new()
    {
        ApiKey = configuration["Maxio:ApiKey"],
        Subdomain = configuration["Maxio:Subdomain"],
        Environment = configuration["Maxio:Environment"],
        BaseUrl = configuration["Maxio:BaseUrl"],
    };

    /// <summary>Refuses to start the host on a missing setting. Names the key, never the value.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (US or EU).");
        if (!Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase) &&
            !Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (required when Maxio:BaseUrl is not set).");
    }

    public static IServiceCollection AddMaxioBilling(IServiceCollection services, IConfiguration configuration)
    {
        var settings = Read(configuration);
        settings.Validate();

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var isEu = settings.Environment!.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase);
                options.Environment = isEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the total is bounded in BillingService

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Used verbatim as the API base address.
                    if (isEu) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                    else options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }
                else if (isEu)
                {
                    options.Server.Production.Eu.Site = settings.Subdomain!;
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });
        return services;
    }
}

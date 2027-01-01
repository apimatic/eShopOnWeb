using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio-backed subscriptions from the "Maxio:" section. Throws at startup when a
    /// required key is missing or blank (key names only are reported, never values).
    /// Settings are captured once: a rotated API key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new MaxioSettings();
        configuration.GetSection(MaxioSettings.SectionName).Bind(settings);
        var problems = settings.Validate();
        if (problems.Length > 0)
            throw new InvalidOperationException("Maxio configuration is invalid: " + string.Join("; ", problems) +
                ". Set it via user-secrets or environment variables (Maxio__ApiKey etc.).");

        services.Configure<MaxioSettings>(o =>
        {
            o.ApiKey = settings.ApiKey;
            o.Subdomain = settings.Subdomain;
            o.ProductFamilyHandle = settings.ProductFamilyHandle;
            o.BaseUrl = settings.BaseUrl;
        });

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                if (!string.IsNullOrWhiteSpace(settings.Subdomain))
                    options.Server.Production.Us.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;   // verbatim override
                options.Timeout = TimeSpan.FromSeconds(10);                      // per attempt; whole-call budget lives in the service
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}

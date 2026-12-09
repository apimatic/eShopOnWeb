using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioRegistration
{
    /// <summary>
    /// Registers the Maxio SDK client (singleton: options are read once, so a rotated key needs a restart)
    /// and the billing services. Throws at startup when the Maxio settings are unusable.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration);
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                var isEu = string.Equals(settings.Environment!.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
                options.Environment = isEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(15); // per attempt; the whole call is bounded in MaxioGateway

                options.Server.Production.Us.Site = settings.Subdomain!;
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Used verbatim as the base address.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<MaxioGateway>();
        services.AddScoped<MaxioClaims>();
        services.AddScoped<PlanService>();
        services.AddScoped<SubscriptionService>();
        return services;
    }
}

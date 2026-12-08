using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new MaxioSettings();
        configuration.GetSection(MaxioSettings.SECTION).Bind(settings);
        // fail fast: the host refuses to start when a setting is missing
        settings.Validate();

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(30); // per attempt; the total is bounded by BillingService
                if (settings.IsEu)
                {
                    options.Environment = ServerEnvironment.Eu;
                    options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                        options.Server.Production.Eu.BaseUrl = settings.BaseUrl.Trim();
                }
                else
                {
                    options.Environment = ServerEnvironment.Us;
                    options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                        options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<BillingService>();
        return services;
    }
}

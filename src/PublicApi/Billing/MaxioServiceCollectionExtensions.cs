using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client and the billing service. Throws at startup when a Maxio setting is missing.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration);
        settings.Validate();

        // The options object is built once when the singleton client is first resolved:
        // a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var us = string.Equals(settings.Environment!.Trim(), "US", StringComparison.OrdinalIgnoreCase);
            options.Environment = us ? ServerEnvironment.Us : ServerEnvironment.Eu;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // verbatim override for both environments
                options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl.Trim();
            }
            else if (us)
            {
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
            }
            else
            {
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            }
            options.Timeout = TimeSpan.FromSeconds(20);        // per attempt; the call budget is in BillingService
            options.Retry = new RetryOptions { MaxRetries = 2 };
            options.Logging = options.Logging with { LogRequestBody = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<BillingService>();
        return services;
    }
}

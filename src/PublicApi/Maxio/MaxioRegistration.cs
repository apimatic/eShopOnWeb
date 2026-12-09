using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioRegistration
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration);
        settings.Validate(); // the host refuses to start without the Maxio settings

        services.AddMaxioAdvancedBillingClient(options =>
        {
            // Built once, when the client is first resolved: a rotated key needs a restart.
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(15); // per attempt; writes override per call
            options.Retry = new RetryOptions { MaxRetries = 2 }; // reads only; writes pass MaxRetries = 0
            var us = string.Equals(settings.Environment, "US", StringComparison.OrdinalIgnoreCase);
            options.Environment = us ? ServerEnvironment.Us : ServerEnvironment.Eu;
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<BillingService>();
        return services;
    }
}

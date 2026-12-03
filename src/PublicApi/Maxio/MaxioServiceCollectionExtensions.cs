using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration); // throws at startup when misconfigured
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Environment = settings.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us;

            if (settings.IsEu)
            {
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                else options.Server.Production.Eu.Site = settings.Subdomain!;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                else options.Server.Production.Us.Site = settings.Subdomain!;
            }

            options.Timeout = TimeSpan.FromSeconds(20);           // per attempt; the whole call is bounded in MaxioBillingService
            options.Retry = new RetryOptions { MaxRetries = 2 };
            options.Logging = new LoggingOptions { LogRequestBody = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}

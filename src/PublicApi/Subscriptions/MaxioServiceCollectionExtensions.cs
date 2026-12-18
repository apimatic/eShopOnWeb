using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, MaxioSettings settings)
    {
        services.AddSingleton(settings);
        services.AddHttpContextAccessor();
        services.AddScoped<IMaxioSubscriptionService, MaxioSubscriptionService>();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey,
                    Password = "x"
                };

                var environment = settings.ResolveEnvironment();
                options.Environment = environment;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    if (environment == ServerEnvironment.Eu)
                    {
                        options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                    }
                    else
                    {
                        options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    }
                }
                else
                {
                    if (environment == ServerEnvironment.Eu)
                    {
                        options.Server.Production.Eu.Site = settings.Subdomain;
                    }
                    else
                    {
                        options.Server.Production.Us.Site = settings.Subdomain;
                    }
                }

                options.Timeout = TimeSpan.FromSeconds(10);
                options.Logging = new LoggingOptions
                {
                    LoggerFactory = null,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    LogRequestBody = false
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        return services;
    }
}

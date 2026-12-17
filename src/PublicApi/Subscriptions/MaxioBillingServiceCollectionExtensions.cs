using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioBillingServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, MaxioOptions options)
    {
        services.AddSingleton(options);
        services.AddScoped<ISubscriptionClaimStore, SubscriptionClaimStore>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        services.AddMaxioAdvancedBillingClient(clientOptions =>
            {
                clientOptions.Environment = options.Environment;
                clientOptions.BasicAuth = new BasicAuthCredentials
                {
                    Username = options.ApiKey,
                    Password = "x"
                };
                clientOptions.Timeout = TimeSpan.FromSeconds(10);
                clientOptions.Retry = new RetryOptions { MaxRetries = 2 };
                clientOptions.Logging = new LoggingOptions
                {
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    LogRequestBody = false
                };

                if (options.Environment == ServerEnvironment.Eu)
                {
                    clientOptions.Server.Production.Eu.Site = options.Subdomain;
                    if (options.BaseUrl is not null)
                    {
                        clientOptions.Server.Production.Eu.BaseUrl = options.BaseUrl;
                    }
                }
                else
                {
                    clientOptions.Server.Production.Us.Site = options.Subdomain;
                    if (options.BaseUrl is not null)
                    {
                        clientOptions.Server.Production.Us.BaseUrl = options.BaseUrl;
                    }
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        return services;
    }
}

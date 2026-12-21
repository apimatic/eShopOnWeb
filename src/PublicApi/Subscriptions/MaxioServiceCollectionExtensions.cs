using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers one long-lived SDK client (the client owns its retry policy and its
    /// connection pool) plus the scoped subscription service that fronts it.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(
        this IServiceCollection services,
        MaxioSettings settings,
        ServerEnvironment environment)
    {
        services.AddSingleton(sp =>
        {
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = environment,
                // Per attempt, not per call. The whole-call budget lives in the service.
                Timeout = TimeSpan.FromSeconds(10),
                // GET/HEAD/PUT/DELETE/OPTIONS retry by default; POST writes are sent
                // with RequestOptions.MaxRetries = 0 at each call site.
                Retry = new RetryOptions { MaxRetries = 3 },
                BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey,
                    Password = "x" // Maxio Basic auth requires the literal password "x".
                },
                // Assigning the factory explicitly stops MAXIO_ADVANCED_BILLING_LOG=trace
                // from silently arming unredacted request-body logging.
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    LogRequestBody = false
                }
            };

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Verbatim override: do not prepend a host or substitute the subdomain.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain;
                options.Server.Production.Eu.Site = settings.Subdomain;
            }

            var httpClient = new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            {
                // options.Timeout bounds each attempt; a finite HttpClient.Timeout
                // would race it and cut attempts short unpredictably.
                Timeout = Timeout.InfiniteTimeSpan
            };

            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddScoped<ISubscriptionBillingService, SubscriptionBillingService>();
        return services;
    }
}

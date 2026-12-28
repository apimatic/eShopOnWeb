using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .ValidateOnStart(); // refuse to boot on a missing/blank setting instead of failing on the first call

        // The SDK client is a singleton and captures these options once; a rotated key needs a restart.
        // Own named HttpClient: infinite HttpClient.Timeout (options.Timeout bounds each attempt) and a recycled
        // connection pool so DNS changes are picked up behind the long-lived client.
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName,
                c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<IOptions<MaxioOptions>>().Value;
            var clientOptions = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = o.ApiKey!, Password = "x" },
                Timeout = TimeSpan.FromSeconds(10), // per attempt; whole-call budget is enforced by SubscriptionService
                // JSON request bodies carry customer email/name: never log them, and pin the factory so
                // MAXIO_ADVANCED_BILLING_LOG=trace cannot switch body logging on.
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                },
            };
            if (!string.IsNullOrWhiteSpace(o.BaseUrl))
                clientOptions.Server.Production.Us.BaseUrl = o.BaseUrl!.Trim();
            else
                clientOptions.Server.Production.Us.Site = o.Subdomain!.Trim();

            var http = sp.GetRequiredService<System.Net.Http.IHttpClientFactory>()
                .CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(http, clientOptions);
        });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionService, SubscriptionService>();
        return services;
    }
}

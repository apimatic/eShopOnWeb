using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionServiceCollectionExtensions
{
    private const string HttpClientName = "Maxio";

    /// <summary>
    /// Binds the Maxio: section, refuses to start when it is incomplete (fail fast, not on the first request),
    /// and registers one long-lived client. The options are captured once: a rotated key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var maxio = configuration.GetSection(MaxioOptions.SectionName).Get<MaxioOptions>() ?? new MaxioOptions();
        maxio.Validate();

        services.AddSingleton(Options.Create(maxio));

        services.AddHttpClient(HttpClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton(sp =>
        {
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                // The API key is the Basic-auth username; the password is the constant "x".
                BasicAuth = new BasicAuthCredentials { Username = maxio.ApiKey!, Password = "x" },
                Timeout = TimeSpan.FromSeconds(10), // per attempt; the whole call is bounded in the service
            };
            options.Server.Production.Us.Site = maxio.Subdomain!;
            if (!string.IsNullOrWhiteSpace(maxio.BaseUrl))
                options.Server.Production.Us.BaseUrl = maxio.BaseUrl!; // verbatim override
            // Set explicitly so MAXIO_ADVANCED_BILLING_LOG can never switch body logging on; bodies stay off.
            options.Logging = options.Logging with
            {
                LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                LogRequestBody = false,
            };
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });

        services.AddSingleton<Turns>();
        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}

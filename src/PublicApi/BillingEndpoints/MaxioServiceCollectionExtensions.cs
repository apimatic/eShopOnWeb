using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout; the whole request is bounded by <see cref="MaxioBillingService.RequestBudget"/>.</summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(8);

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration); // fail fast at startup
        services.AddSingleton(settings);

        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        // Built once, captured in the singleton: a rotated key needs a restart.
        services.AddSingleton(sp =>
        {
            var useUs = string.Equals(settings.Environment!.Trim(), "US", StringComparison.OrdinalIgnoreCase);
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = useUs ? ServerEnvironment.Us : ServerEnvironment.Eu,
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Timeout = AttemptTimeout,
                Retry = new RetryOptions { MaxRetries = 2 },
                Logging = new LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>() }
            };

            if (useUs)
            {
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}

using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioBillingRegistration
{
    private const string HttpClientName = "MaxioAdvancedBilling";

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var environmentName = configuration["MAXIO_ENVIRONMENT"];
        var useEu = string.Equals(environmentName, "eu", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(environmentName) &&
            !useEu &&
            !string.Equals(environmentName, "us", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("MAXIO_ENVIRONMENT must select the us or eu Advanced Billing hosting region.");
        }

        services.AddOptions<MaxioBillingOptions>()
            .Bind(configuration.GetSection(MaxioBillingOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, client => client.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(serviceProvider =>
        {
            var settings = serviceProvider.GetRequiredService<IOptions<MaxioBillingOptions>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = useEu ? ServerEnvironment.Eu : ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                Timeout = TimeSpan.FromSeconds(10),
                Retry = new RetryOptions { MaxRetries = 2 },
                Logging = new LoggingOptions
                {
                    LoggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                }
            };

            if (useEu && !string.IsNullOrEmpty(settings.BaseUrl))
            {
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            else if (useEu)
            {
                options.Server.Production.Eu.Site = settings.Subdomain;
            }
            else if (!string.IsNullOrEmpty(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain;
            }

            var httpClient = serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddScoped<MaxioSubscriptionService>();
        services.AddHostedService<MaxioReconciliationWorker>();
        return services;
    }
}

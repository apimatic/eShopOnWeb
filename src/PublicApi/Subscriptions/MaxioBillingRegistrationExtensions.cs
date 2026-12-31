using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioBillingRegistrationExtensions
{
    private const string MaxioHttpClientName = "MaxioAdvancedBilling";

    public static ServerEnvironment GetServerEnvironmentFromEnvironment()
    {
        return Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT")?.Trim().ToLowerInvariant() switch
        {
            "us" => ServerEnvironment.Us,
            "eu" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("MAXIO_ENVIRONMENT must be set to a supported Maxio hosting region (us or eu).")
        };
    }

    public static IServiceCollection AddMaxioSubscriptionBilling(
        this IServiceCollection services,
        IConfiguration configuration,
        ServerEnvironment serverEnvironment)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection("Maxio"))
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ApiKey), "Maxio:ApiKey must be configured.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.Subdomain), "Maxio:Subdomain must be configured.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ProductFamilyHandle), "Maxio:ProductFamilyHandle must be configured.")
            .ValidateOnStart();

        services.AddHttpClient(MaxioHttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        services.AddSingleton<MaxioAdvancedBillingClient>(serviceProvider =>
        {
            var settings = serviceProvider.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = serverEnvironment,
                BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey,
                    Password = "x"
                },
                Timeout = TimeSpan.FromSeconds(5),
                Retry = new RetryOptions
                {
                    MaxRetries = 1,
                    Delay = TimeSpan.FromMilliseconds(250)
                },
                Logging = new LoggingOptions
                {
                    LoggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                }
            };

            if (serverEnvironment == ServerEnvironment.Us)
            {
                options.Server.Production.Us.Site = settings.Subdomain;
                if (settings.BaseUrl is not null)
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }
            }
            else
            {
                options.Server.Production.Eu.Site = settings.Subdomain;
                if (settings.BaseUrl is not null)
                {
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
            }

            var httpClient = serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioHttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddScoped<MaxioSubscriptionService>();
        return services;
    }
}

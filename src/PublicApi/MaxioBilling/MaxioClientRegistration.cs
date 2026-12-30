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

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public static class MaxioClientRegistration
{
    private const string ConfigurationSection = "Maxio";
    private const string HttpClientName = "MaxioAdvancedBilling";

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioBillingSettings>()
            .Bind(configuration.GetSection(ConfigurationSection))
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ApiKey), "Maxio:ApiKey is required.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.Subdomain), "Maxio:Subdomain is required.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(settings => string.IsNullOrWhiteSpace(settings.BaseUrl) || Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _), "Maxio:BaseUrl must be an absolute URL when configured.")
            .Validate(_ => IsSupportedRegion(Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT")), "MAXIO_ENVIRONMENT must be US or EU.")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, httpClient =>
            {
                httpClient.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(serviceProvider =>
        {
            var settings = serviceProvider.GetRequiredService<IOptions<MaxioBillingSettings>>().Value;
            var region = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT")!.Trim();
            var sdkEnvironment = string.Equals(region, "EU", StringComparison.OrdinalIgnoreCase)
                ? ServerEnvironment.Eu
                : ServerEnvironment.Us;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = sdkEnvironment,
                BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey,
                    Password = "x"
                },
                Retry = new RetryOptions { MaxRetries = 1 },
                Timeout = TimeSpan.FromSeconds(8),
                Logging = new LoggingOptions
                {
                    LoggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                }
            };

            var server = options.Server.Production;
            if (string.Equals(region, "EU", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    server.Eu.Site = settings.Subdomain;
                }
                else
                {
                    server.Eu.BaseUrl = settings.BaseUrl;
                }
            }
            else if (string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                server.Us.Site = settings.Subdomain;
            }
            else
            {
                server.Us.BaseUrl = settings.BaseUrl;
            }

            var httpClient = serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddScoped<MaxioSubscriptionService>();
        services.AddHostedService<MaxioReconciliationWorker>();
        return services;
    }

    private static bool IsSupportedRegion(string? region) =>
        string.Equals(region?.Trim(), "US", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(region?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
}

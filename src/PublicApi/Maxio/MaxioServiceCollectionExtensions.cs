using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var options = ReadOptions(configuration);
        var environment = options.ToServerEnvironment();

        services.AddSingleton(options);
        services.AddSingleton(_ =>
        {
            var httpClient = new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            {
                Timeout = Timeout.InfiniteTimeSpan
            };

            var clientOptions = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials
                {
                    Username = options.ApiKey,
                    Password = "x"
                },
                Environment = environment,
                Timeout = TimeSpan.FromSeconds(10),
                Retry = new RetryOptions
                {
                    IdempotentMethods = [HttpMethod.Get, HttpMethod.Head]
                },
                Logging = new LoggingOptions
                {
                    LoggerFactory = _.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    RedactedKeys =
                    [
                        "sig", "signature", "access_token", "apikey", "api_key",
                        "client_secret", "password", "refresh_token", "code", "assertion",
                        "client_assertion", "email", "first_name", "last_name"
                    ]
                }
            };

            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                if (environment == MaxioAdvancedBilling.Servers.ServerEnvironment.Eu)
                {
                    clientOptions.Server.Production.Eu.BaseUrl = options.BaseUrl;
                }
                else
                {
                    clientOptions.Server.Production.Us.BaseUrl = options.BaseUrl;
                }
            }
            else if (environment == MaxioAdvancedBilling.Servers.ServerEnvironment.Eu)
            {
                clientOptions.Server.Production.Eu.Site = options.Subdomain;
            }
            else
            {
                clientOptions.Server.Production.Us.Site = options.Subdomain;
            }

            return new MaxioAdvancedBillingClient(httpClient, clientOptions);
        });

        services.AddScoped<MaxioBillingService>();
        return services;
    }

    private static MaxioOptions ReadOptions(IConfiguration configuration)
    {
        var section = configuration.GetSection("Maxio");
        var options = new MaxioOptions
        {
            ApiKey = section["ApiKey"] ?? string.Empty,
            Subdomain = section["Subdomain"] ?? string.Empty,
            Environment = section["Environment"] ?? "US",
            BaseUrl = section["BaseUrl"]
        };

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            options.ApiKey = Environment.GetEnvironmentVariable("MAXIO_API_KEY") ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            options.Subdomain = Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN") ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(section["Environment"]))
        {
            options.Environment = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT") ?? options.Environment;
        }

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Set it in configuration or the MAXIO_API_KEY environment variable before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl) && string.IsNullOrWhiteSpace(options.Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured. Set it in configuration or the MAXIO_SITE_SUBDOMAIN environment variable before starting the app.");
        }

        _ = options.ToServerEnvironment();
        return options;
    }
}

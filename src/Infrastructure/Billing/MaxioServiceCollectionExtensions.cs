using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Core.Hooks;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);
        services.AddOptions<MaxioOptions>()
            .Bind(section)
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Maxio:ApiKey is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Subdomain), "Maxio:Subdomain is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle), "Maxio:ProductFamilyHandle is not configured.")
            .ValidateOnStart();

        var options = section.Get<MaxioOptions>() ?? new MaxioOptions();
        ValidateMaxioOptions(options);
        services.AddSingleton(options);

        services.AddHttpClient(ServiceCollectionExtensions.HttpClientName)
            .ConfigureHttpClient(static client => client.Timeout = Timeout.InfiniteTimeSpan)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.TryAddSingleton(sp =>
        {
            var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
            var transportLogger = loggerFactory.CreateLogger("MaxioAdvancedBilling.Transport");

            var clientOptions = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials
                {
                    Username = options.ApiKey.Trim(),
                    Password = "x"
                },
                Timeout = TimeSpan.FromSeconds(10),
                Retry = new RetryOptions
                {
                    MaxRetries = 1
                },
                Logging = new LoggingOptions
                {
                    LoggerFactory = loggerFactory,
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                },
                Hooks =
                [
                    SdkHook.OnResponse((response, context) =>
                    {
                        var requestId = TryGetRequestId(response);
                        if (requestId is not null)
                        {
                            transportLogger.LogDebug(
                                "Maxio response {StatusCode} request id {RequestId} for {Method} {Path}",
                                (int)response.StatusCode,
                                requestId,
                                context.Method,
                                context.Uri.GetLeftPart(UriPartial.Path));
                        }
                    })
                ]
            };

            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                clientOptions.Server.Production.Us.BaseUrl = options.BaseUrl.Trim();
            }
            else
            {
                clientOptions.Server.Production.Us.Site = options.Subdomain.Trim();
            }

            var httpClient = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, clientOptions);
        });

        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        return services;
    }

    private static void ValidateMaxioOptions(MaxioOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Set it via environment variable MAXIO_API_KEY, user-secrets, or your secret store before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured. Set it via environment variable MAXIO_SITE_SUBDOMAIN, user-secrets, or your secret store before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio:ProductFamilyHandle is not configured. Set it via environment variable MAXIO_DEFAULT_PRODUCT_FAMILY, user-secrets, or your secret store before starting the app.");
        }
    }

    private static string? TryGetRequestId(HttpResponseMessage response)
    {
        foreach (var header in new[] { "X-Request-Id", "Request-Id", "X-Maxio-Request-Id" })
        {
            if (response.Headers.TryGetValues(header, out var values))
            {
                var value = values.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
        }

        return null;
    }
}

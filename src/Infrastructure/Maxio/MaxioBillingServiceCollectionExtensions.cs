using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioBillingServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .Validate(
                o => !string.IsNullOrWhiteSpace(o.ApiKey),
                "Maxio:ApiKey is not configured. Set it via user-secrets or the MAXIO_API_KEY environment variable.")
            .Validate(
                o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle),
                "Maxio:ProductFamilyHandle is not configured. Set it via user-secrets or the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable.")
            .Validate(
                o => !string.IsNullOrWhiteSpace(o.BaseUrl) || !string.IsNullOrWhiteSpace(o.Subdomain),
                "Maxio:Subdomain is required when Maxio:BaseUrl is not configured. Set it via user-secrets or the MAXIO_SITE_SUBDOMAIN environment variable.")
            .Validate(
                o => string.IsNullOrWhiteSpace(o.BaseUrl) ||
                     (Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var uri) &&
                      (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)),
                "Maxio:BaseUrl must be an absolute HTTP(S) URL when set.")
            .ValidateOnStart();

        // The SDK client is long-lived. HttpClient's own timeout is disabled so
        // the SDK's per-attempt Timeout is the only per-attempt bound; the
        // integration boundary supplies the whole-call cancellation budget.
        services.AddSingleton<MaxioAdvancedBillingClient>(sp =>
        {
            var maxio = sp.GetRequiredService<IOptions<MaxioOptions>>().Value;
            var loggerFactory = sp.GetRequiredService<ILoggerFactory>();

            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            };
            var httpClient = new HttpClient(handler)
            {
                Timeout = System.Threading.Timeout.InfiniteTimeSpan
            };

            var clientOptions = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials
                {
                    Username = maxio.ApiKey!,
                    Password = "x"
                },
                Timeout = TimeSpan.FromSeconds(10),
                Retry = new RetryOptions { MaxRetries = 3 },
                Logging = new LoggingOptions
                {
                    LoggerFactory = loggerFactory,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    LogRequestBody = false
                }
            };

            if (!string.IsNullOrWhiteSpace(maxio.BaseUrl))
            {
                clientOptions.Server.Production.Us.BaseUrl = maxio.BaseUrl;
            }
            else
            {
                clientOptions.Server.Production.Us.Site = maxio.Subdomain!;
            }

            return new MaxioAdvancedBillingClient(httpClient, clientOptions);
        });

        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();

        return services;
    }
}
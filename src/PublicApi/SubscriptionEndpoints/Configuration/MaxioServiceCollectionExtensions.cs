using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Configuration;

public static class MaxioServiceCollectionExtensions
{
    private const string MaxioHttpClientName = "eShop.MaxioAdvancedBilling";
    private const string BasicPassword = "x"; // protocol constant documented by the SDK, not a secret

    public static IServiceCollection AddMaxioSubscriptionBilling(
        this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>()
            ?? new MaxioSettings();
        Validate(settings);

        // One validated snapshot, captured in the singleton client when it is first resolved.
        services.AddSingleton(settings);
        services.AddScoped<ISubscriptionBillingService, SubscriptionBillingService>();

        services.AddHttpClient(MaxioHttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton, so the connection pool must rotate DNS itself.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(serviceProvider =>
        {
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                // Per attempt. The service adds one whole-call cancellation token for all calls.
                Timeout = TimeSpan.FromSeconds(15),
                TimeProvider = serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System,
                // API key is the Basic username; the password is the SDK's fixed protocol value.
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = BasicPassword },
                Logging = new LoggingOptions
                {
                    // Assigned explicitly so MAXIO_ADVANCED_BILLING_LOG cannot arm body logging.
                    LoggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    RedactedKeys =
                    [
                        "sig", "signature", "access_token", "apikey", "api_key", "client_secret",
                        "password", "refresh_token", "code", "assertion", "client_assertion",
                        "email", "first_name", "last_name", "reference", "customer"
                    ]
                }
            };

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // A full URL is used verbatim; no site template is applied.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
            }

            var httpClient = serviceProvider.GetRequiredService<IHttpClientFactory>()
                .CreateClient(MaxioHttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        return services;
    }

    private static void Validate(MaxioSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Set it from MAXIO_API_KEY before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio:ProductFamilyHandle is not configured. Set it from MAXIO_DEFAULT_PRODUCT_FAMILY before starting the app.");
        }

        var hasBaseUrl = !string.IsNullOrWhiteSpace(settings.BaseUrl);
        if (!hasBaseUrl && string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured. Set it from MAXIO_SITE_SUBDOMAIN, or set Maxio:BaseUrl.");
        }

        if (hasBaseUrl && !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URI when supplied.");
        }
    }
}

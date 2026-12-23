using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.MaxioBilling;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>Bound on ONE attempt of one HTTP call to Maxio. The whole-request bound lives in SubscriptionService.</summary>
    internal static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Retries for reads (GET). Writes are sent with retries off — see MaxioSubscriptionBillingGateway.</summary>
    internal const int ReadRetries = 2;

    /// <summary>
    /// Registers Maxio Advanced Billing as the store's <see cref="ISubscriptionBillingGateway"/>:
    /// settings bound from the <c>Maxio</c> section and validated at start-up, one long-lived SDK client.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.TryAddSingleton(TimeProvider.System);

        // Registered before AddMaxioAdvancedBillingClient so that this factory is the client (the SDK's own
        // registration is TryAdd). Built once, on first use, and kept for the process lifetime: a rotated
        // Maxio:ApiKey takes effect on restart.
        services.AddSingleton(serviceProvider =>
        {
            var settings = serviceProvider.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var httpClient = serviceProvider.GetRequiredService<IHttpClientFactory>()
                .CreateClient(ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, CreateClientOptions(
                settings,
                serviceProvider.GetRequiredService<ILoggerFactory>(),
                serviceProvider.GetRequiredService<TimeProvider>()));
        });

        // The SDK's named HttpClient (no HttpClient.Timeout of its own). The client above holds it for the
        // process lifetime, so recycle pooled connections on a timer to keep picking up DNS changes.
        services.AddMaxioAdvancedBillingClient()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<ISubscriptionBillingGateway, MaxioSubscriptionBillingGateway>();
        return services;
    }

    internal static MaxioAdvancedBillingClientOptions CreateClientOptions(
        MaxioSettings settings, ILoggerFactory loggerFactory, TimeProvider timeProvider)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            // The SDK's environments are hosting regions; the server options that are read are the ones of
            // the environment selected here, so the site / base URL below are set on Production.Us.
            Environment = ServerEnvironment.Us,
            Timeout = PerAttemptTimeout,
            Retry = new RetryOptions { MaxRetries = ReadRetries },
            TimeProvider = timeProvider,
            BasicAuth = new BasicAuthCredentials
            {
                Username = settings.ApiKey!,
                Password = "x", // protocol constant documented by the provider, not a secret
            },
        };

        if (settings.HasBaseUrl)
        {
            // Maxio:BaseUrl is used verbatim instead of the address derived from the subdomain.
            options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
        }
        else
        {
            options.Server.Production.Us.Site = settings.Subdomain!;
        }

        // Request bodies carry personal data (customer name / e-mail): never log them. Assigning the logger
        // factory explicitly also keeps the MAXIO_ADVANCED_BILLING_LOG environment variable from switching
        // body logging on from outside the code.
        options.Logging = options.Logging with
        {
            LoggerFactory = loggerFactory,
            LogRequestBody = false,
            LogRequestHeaders = false,
            LogResponseHeaders = false,
        };

        return options;
    }
}

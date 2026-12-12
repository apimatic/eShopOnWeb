using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>The password half of Maxio Basic auth: the API key is the user name and the password is "x".</summary>
    private const string BasicAuthPassword = "x";

    /// <summary>
    /// Registers recurring-subscription billing with Maxio Advanced Billing as the system of record: validated
    /// <see cref="MaxioOptions"/> (startup fails on a missing setting), the SDK client, the gateway, the local
    /// enrollment store and the subscription service.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>());

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new SubscriptionSettlementPolicy());
        services.AddMemoryCache();

        // Registered before AddMaxioAdvancedBillingClient so this registration wins (the SDK uses TryAdd); it
        // builds on the SDK's own named HttpClient, so the transport configured below applies to it.
        // The options object is built once, on first resolve: a rotated API key takes effect after a restart.
        services.TryAddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioOptions>>().Value;
            var clientOptions = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = BasicAuthPassword },
                Timeout = settings.AttemptTimeout,
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
                // LoggerFactory is assigned explicitly so MAXIO_ADVANCED_BILLING_LOG can never switch on body
                // logging; request bodies carry customer PII (name, e-mail) and stay unlogged.
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
            };

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                clientOptions.Server.Production.Us.BaseUrl = settings.BaseUrl; // verbatim override
            }
            else
            {
                clientOptions.Server.Production.Us.Site = settings.Subdomain!.Trim();
            }

            var httpClient = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, clientOptions);
        });

        services.AddMaxioAdvancedBillingClient()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client is a process-lifetime singleton: recycle pooled connections so DNS changes on the
                // provider side are picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<ISubscriptionBillingGateway, MaxioSubscriptionBillingGateway>();
        services.AddScoped<ISubscriptionEnrollmentStore, SubscriptionEnrollmentStore>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}

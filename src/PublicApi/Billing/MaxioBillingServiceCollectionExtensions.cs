using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio-backed <see cref="ISubscriptionBillingService"/>. The host refuses to start when a
    /// required <c>Maxio:*</c> setting is missing or malformed (ValidateOnStart).
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        // The SDK's named HttpClient (same name the SDK's own registration uses, so transport customisations
        // and test stubs attach by that name). HttpClient.Timeout is infinite: options.Timeout is the
        // per-attempt bound. The client below is a process-lifetime singleton, so pooled connections are
        // recycled to pick up DNS changes.
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        // One long-lived SDK client, built on first resolve from validated settings. A rotated API key takes
        // effect after a process restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, BuildClientOptions(
                settings,
                sp.GetRequiredService<ILoggerFactory>(),
                sp.GetService<TimeProvider>() ?? TimeProvider.System));
        });

        services.AddSingleton<ConvergeGate>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    internal static MaxioAdvancedBillingClientOptions BuildClientOptions(MaxioSettings settings, ILoggerFactory loggerFactory, TimeProvider timeProvider)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            // Set in code, so the SDK's MAXIO_ADVANCED_BILLING_BASIC_AUTH_* fallback is never read.
            // Maxio Basic auth: username = API key, password = "x".
            BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
            Environment = ServerEnvironment.Us,
            Timeout = settings.AttemptTimeout,
            Retry = new RetryOptions { MaxRetries = settings.MaxRetries },
            TimeProvider = timeProvider,
            // LogRequestBody stays off: customer PII travels in JSON bodies. Assigning LoggerFactory explicitly
            // also disables the SDK's MAXIO_ADVANCED_BILLING_LOG environment switch.
            Logging = new LoggingOptions { LoggerFactory = loggerFactory, LogRequestBody = false },
        };

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            // Verbatim override; it must sit on the node of the selected environment (Us) to be read.
            options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
        }
        else
        {
            options.Server.Production.Us.Site = settings.Subdomain!;
        }

        return options;
    }
}

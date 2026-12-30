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
    /// Registers Maxio-backed subscription billing: validated <see cref="MaxioSettings"/> (the host refuses to start
    /// when a required <c>Maxio:*</c> key is missing), one long-lived <see cref="MaxioAdvancedBillingClient"/> on the
    /// SDK's named HttpClient, and <see cref="ISubscriptionBillingService"/>.
    /// </summary>
    public static IHttpClientBuilder AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddMemoryCache();
        services.AddSingleton<Converge>();
        services.AddSingleton(sp => new ConcurrencySlots(sp.GetRequiredService<IOptions<MaxioSettings>>().Value.MaxConcurrentRequests));

        var httpClientBuilder = services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            // The SDK client below is a singleton holding one HttpClient: recycle pooled connections so DNS changes are seen.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            .AddHttpMessageHandler(sp => new ConcurrencyLimitingHandler(sp.GetRequiredService<ConcurrencySlots>().Semaphore));

        services.AddSingleton(sp =>
        {
            // Built once, on first resolution; a rotated key takes effect on the next process start.
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" },
                Timeout = settings.AttemptTimeout,
                // Reads may retry; every write call passes MaxRetries = 0 and is reconciled by re-reading Maxio.
                Retry = new RetryOptions { MaxRetries = 2 },
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
                Logging = new LoggingOptions
                {
                    // Assigned explicitly so the MAXIO_ADVANCED_BILLING_LOG variable can never switch on body logging.
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false, // customer bodies carry names and email
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
            };

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();   // verbatim override
            else
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();

            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return httpClientBuilder;
    }

    private sealed class ConcurrencySlots
    {
        public ConcurrencySlots(int size) => Semaphore = new SemaphoreSlim(size, size);
        public SemaphoreSlim Semaphore { get; }
    }
}

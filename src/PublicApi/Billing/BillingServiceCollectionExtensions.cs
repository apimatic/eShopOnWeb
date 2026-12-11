using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>Per-attempt bound on one Maxio HTTP request; the whole-call budget is <see cref="MaxioSubscriptionBillingService.CallBudget"/>.</summary>
    internal static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing: validated settings (the host refuses to start
    /// without them), one long-lived SDK client, and the billing service.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services)
    {
        services.AddOptions<MaxioSettings>()
            .BindConfiguration(MaxioSettings.SectionName)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // Registered before AddMaxioAdvancedBillingClient so this factory (which can read validated options and the
        // container's logger) wins its TryAddSingleton; it still builds on the SDK's own named HttpClient so the
        // transport configured below applies. Options are captured once: a rotated key needs a process restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;

            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Timeout = AttemptTimeout,
                // POST stays out of IdempotentMethods: writes are only resent on 408/425/429/503; every other
                // uncertain write outcome is settled by the Converge re-find.
                Retry = new RetryOptions { MaxRetries = 2 },
                // Set explicitly: keeps request bodies (customer email/names) out of logs and disarms the
                // MAXIO_ADVANCED_BILLING_LOG environment switch.
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            };

            if (!string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                options.Server.Production.Us.Site = settings.Subdomain.Trim();
            }

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Optional override, used verbatim (on the selected environment, or it would be ignored).
                options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
            }

            var httpClient = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddMaxioAdvancedBillingClient()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client is a singleton: recycle pooled connections so DNS changes are picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        services.AddScoped<BillingShopperResolver>();

        return services;
    }
}

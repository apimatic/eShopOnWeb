using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout for one Maxio HTTP request.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Registers the Maxio Advanced Billing client and the subscription billing service.
    /// The host refuses to start when the <c>Maxio:</c> settings are missing or invalid.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The SDK's own named HttpClient (tests swap its primary handler by this name). The client below is a
        // singleton holding one HttpClient for the process lifetime, so the pool must recycle connections on a
        // timer to pick up DNS changes; the per-attempt bound is options.Timeout, so HttpClient.Timeout is off.
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        // Built once, when first resolved; a rotated API key takes effect after a restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                Timeout = AttemptTimeout,
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
                BasicAuth = new BasicAuthCredentials
                {
                    // Maxio: the username is the API key and the password is the literal "x".
                    Username = settings.ApiKey!,
                    Password = "x",
                },
                // Assigned explicitly: request bodies carry personal data (customer name/email), so bodies and
                // headers are never logged, and the SDK's logging environment variable is disarmed.
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
            };

            if (!string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                options.Server.Production.Us.Site = settings.Subdomain.Trim();
            }
            if (settings.HasBaseUrlOverride)
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!.Trim();
            }

            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddSingleton<KeyedTurns>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }
}

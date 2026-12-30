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
    /// <summary>Name of the <see cref="HttpClient"/> the Maxio SDK client sends through (tests swap its handler).</summary>
    public const string MaxioHttpClientName = "MaxioAdvancedBilling";

    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing: settings bound from <c>Maxio:</c> and
    /// validated at startup, one long-lived SDK client, and the billing service.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart(); // refuse to boot on a missing/blank credential instead of failing the first request

        // The SDK's per-attempt Timeout is the only per-attempt bound, so the HttpClient's own timeout is infinite.
        // The SDK client is a singleton holding this HttpClient for the process lifetime: recycle pooled
        // connections so a DNS change at Maxio is picked up without a restart.
        services.AddHttpClient(MaxioHttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        // Built once, on first resolution. A rotated API key takes effect after a process restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                Timeout = settings.AttemptTimeout,
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
                // Set explicitly so the SDK's own log environment variable can never switch body logging on.
                // Customer creation carries PII (name, email): bodies and headers stay out of the logs.
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
                BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey!, // validated non-blank at startup
                    Password = "x",
                },
            };

            if (!string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                options.Server.Production.Us.Site = settings.Subdomain.Trim();
                options.Server.Production.Eu.Site = settings.Subdomain.Trim();
            }

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Maxio:BaseUrl is an override used verbatim instead of the subdomain-derived address.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }

            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioHttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddSingleton<KeyedTurns>();
        services.AddScoped<IBillingCustomerDirectory, IdentityBillingCustomerDirectory>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }
}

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

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>Name of the HttpClient the Maxio SDK client is built on (tests swap its primary handler).</summary>
    public const string HttpClientName = "Maxio.AdvancedBilling";

    /// <summary>
    /// Registers Maxio-backed subscription billing: validated settings (checked at startup), one long-lived
    /// SDK client, and <see cref="ISubscriptionBillingService"/>.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The SDK client is a singleton holding one HttpClient for the process lifetime, so recycle pooled
        // connections on a timer to pick up DNS changes; options.Timeout is the per-attempt bound instead of
        // HttpClient.Timeout.
        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton(CreateClient);
        services.AddMemoryCache();
        services.AddSingleton<KeyedTurns>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    private static MaxioAdvancedBillingClient CreateClient(IServiceProvider sp)
    {
        // Built once, on first resolution: a rotated API key takes effect after a process restart.
        var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;

        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = settings.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us,
            // Set in code so the SDK's own MAXIO_ADVANCED_BILLING_BASIC_AUTH_* variables are never consulted.
            // Maxio's Basic scheme: user name = API key, password = "x".
            BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" },
            Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds),
            TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            // LoggerFactory assigned explicitly so MAXIO_ADVANCED_BILLING_LOG can never switch on body logging;
            // bodies carry customer PII (name, e-mail), so they are never logged.
            Logging = new LoggingOptions
            {
                LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
            },
        };

        // Used verbatim (only a trailing slash is dropped, since every operation path starts with one).
        var baseUrl = settings.BaseUrl?.Trim().TrimEnd('/');
        var site = settings.Subdomain?.Trim() ?? string.Empty;
        if (settings.IsEu)
        {
            options.Server.Production.Eu.Site = site;
            if (!string.IsNullOrEmpty(baseUrl))
            {
                options.Server.Production.Eu.BaseUrl = baseUrl;
            }
        }
        else
        {
            options.Server.Production.Us.Site = site;
            if (!string.IsNullOrEmpty(baseUrl))
            {
                options.Server.Production.Us.BaseUrl = baseUrl;
            }
        }

        var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
        return new MaxioAdvancedBillingClient(httpClient, options);
    }
}

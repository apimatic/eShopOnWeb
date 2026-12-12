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
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>Per-attempt bound on one Maxio HTTP attempt.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>SDK retries per call (GETs on 408/425/429/5xx/transport; POSTs only on 408/425/429/503).</summary>
    public const int MaxRetries = 2;

    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing: validated <see cref="MaxioSettings"/>
    /// (the host refuses to start when they are incomplete), one long-lived <see cref="MaxioAdvancedBillingClient"/>,
    /// the duplicate-prevention claim store and <see cref="ISubscriptionBillingService"/>.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>());

        services.TryAddSingleton(TimeProvider.System);
        services.AddMemoryCache();

        // The SDK's own named HttpClient. The client below is a singleton holding one HttpClient for the process
        // lifetime, so the pool recycles connections on a timer to pick up DNS changes. HttpClient.Timeout stays
        // infinite: options.Timeout is the one per-attempt bound, and the service's budget token bounds a call.
        services.AddHttpClient(ServiceCollectionExtensions.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            })
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        services.TryAddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, BuildClientOptions(settings, sp));
        });

        services.TryAddSingleton<BillingClaimStore>();
        services.TryAddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    /// <summary>
    /// Built once, when the client is first resolved. A rotated API key therefore takes effect on the next
    /// process restart.
    /// </summary>
    internal static MaxioAdvancedBillingClientOptions BuildClientOptions(MaxioSettings settings, IServiceProvider sp)
    {
        var environment = settings.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = environment,
            BasicAuth = new BasicAuthCredentials
            {
                // "The username is a Maxio Chargify API key. The password is x."
                Username = settings.ApiKey!.Trim(),
                Password = "x",
            },
            Timeout = AttemptTimeout,
            Retry = new RetryOptions { MaxRetries = MaxRetries },
            TimeProvider = sp.GetRequiredService<TimeProvider>(),
            // LoggerFactory is assigned explicitly so MAXIO_ADVANCED_BILLING_LOG can never switch on body logging;
            // CreateCustomer carries PII (email, names), so request bodies are never logged.
            Logging = new LoggingOptions
            {
                LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
            },
        };

        // Only the selected environment's server options are read, so configure that one.
        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
        var site = settings.Subdomain?.Trim() ?? string.Empty;
        if (settings.IsEu)
        {
            if (baseUrl is not null) options.Server.Production.Eu.BaseUrl = baseUrl;
            else options.Server.Production.Eu.Site = site;
        }
        else
        {
            if (baseUrl is not null) options.Server.Production.Us.BaseUrl = baseUrl;
            else options.Server.Production.Us.Site = site;
        }

        return options;
    }
}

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

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Name of the <see cref="HttpClient"/> the Maxio SDK client sends through.</summary>
    public const string HttpClientName = "Maxio";

    /// <summary>
    /// Per-attempt bound. The whole-call bound is the per-request budget in
    /// <see cref="MaxioSubscriptionBillingService"/>; this only stops one hung attempt eating it.
    /// </summary>
    internal static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing. Settings come from the
    /// <c>Maxio:</c> section and are validated when the host starts.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The SDK client is a long-lived singleton holding one HttpClient, so the pool must recycle
        // connections itself to pick up DNS changes. HttpClient.Timeout stays infinite: the SDK's
        // per-attempt Timeout and the per-request budget are the bounds.
        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
            var options = BuildClientOptions(settings, loggerFactory);
            loggerFactory.CreateLogger(typeof(MaxioSubscriptionBillingService))
                .LogInformation("Maxio billing client created for {MaxioHost}", DescribeTarget(options));
            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddSingleton<Converge>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    internal static MaxioAdvancedBillingClientOptions BuildClientOptions(MaxioSettings settings, ILoggerFactory loggerFactory)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            // Set in code from Maxio:ApiKey; the SDK's own MAXIO_ADVANCED_BILLING_BASIC_AUTH_* variables
            // are never the source. Maxio's Basic scheme: username = API key, password = "x".
            BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" },
            Timeout = AttemptTimeout,
            // GETs are retried on 408/425/429/5xx/transport/timeout; POSTs only on 408/425/429/503
            // (the provider did not process them). Every other write failure goes through Converge.
            Retry = new RetryOptions { MaxRetries = 2 },
            // Assigned explicitly so MAXIO_ADVANCED_BILLING_LOG can never switch on body logging;
            // request bodies carry personal data (customer e-mail and name) and stay unlogged.
            Logging = new LoggingOptions
            {
                LoggerFactory = loggerFactory,
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
            },
        };

        // Production is the only server group the integration touches; both of its environments are
        // configured so the selected one (Us, the default) never falls back to the placeholder site.
        if (settings.HasBaseUrlOverride)
        {
            var baseUrl = settings.BaseUrl!.Trim();
            options.Server.Production.Us.BaseUrl = baseUrl;
            options.Server.Production.Eu.BaseUrl = baseUrl;
        }
        else
        {
            var site = settings.Subdomain!.Trim();
            options.Server.Production.Us.Site = site;
            options.Server.Production.Eu.Site = site;
        }

        options.Environment = ServerEnvironment.Us;
        return options;
    }

    /// <summary>The API host the configuration resolves to — safe to log (no credentials).</summary>
    internal static string DescribeTarget(MaxioAdvancedBillingClientOptions options) =>
        options.Server.Production.Us.BaseUrl.Replace("{site}", options.Server.Production.Us.Site);
}

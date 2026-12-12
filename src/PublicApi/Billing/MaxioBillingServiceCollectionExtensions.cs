using System;
using System.Collections.Generic;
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
    /// <summary>Name of the <see cref="HttpClient"/> the Maxio SDK client sends through (tests stub its handler).</summary>
    public const string HttpClientName = "MaxioAdvancedBilling";

    /// <summary>Upper bound for one HTTP attempt to Maxio. Whole-call budgets live in <see cref="MaxioSubscriptionBillingService"/>.</summary>
    internal static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The deployment variables that carry the Maxio settings, and the <c>Maxio:</c> keys they feed. They are not in
    /// the <c>Maxio__Key</c> shape the default environment provider maps, so they are mapped here.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> EnvironmentVariableMap = new Dictionary<string, string>
    {
        ["MAXIO_API_KEY"] = "Maxio:ApiKey",
        ["MAXIO_SITE_SUBDOMAIN"] = "Maxio:Subdomain",
        ["MAXIO_DEFAULT_PRODUCT_FAMILY"] = "Maxio:ProductFamilyHandle",
    };

    /// <summary>
    /// Maps <c>MAXIO_API_KEY</c>, <c>MAXIO_SITE_SUBDOMAIN</c> and <c>MAXIO_DEFAULT_PRODUCT_FAMILY</c> onto their
    /// <c>Maxio:</c> keys. Call it after user-secrets are loaded: a set variable overrides a user-secret, and an
    /// unset or blank one leaves the existing value alone.
    /// </summary>
    public static IConfigurationBuilder AddMaxioEnvironmentVariables(this IConfigurationBuilder builder)
    {
        var values = new Dictionary<string, string?>();
        foreach (var (variable, key) in EnvironmentVariableMap)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                values[key] = value;
            }
        }

        return builder.AddInMemoryCollection(values);
    }

    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing: validated settings (the host refuses to start
    /// without them), one long-lived SDK client, and <see cref="ISubscriptionBillingService"/>.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();

        // The SDK client is a singleton holding one HttpClient for the process lifetime, so the factory's handler
        // rotation never applies: recycle pooled connections on a timer to pick up DNS changes. The SDK's per-attempt
        // Timeout is the only per-attempt bound, so the HttpClient's own timeout is switched off.
        services.AddHttpClient(HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        // Options are read once, when the client is first resolved; a rotated API key takes effect on restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioOptions>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                // Maxio's Basic scheme: the API key is the user name and the password is the literal "x".
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Timeout = AttemptTimeout,
                // An explicit factory keeps MAXIO_ADVANCED_BILLING_LOG from switching body logging on; request bodies
                // carry the customer's name and email and are never logged.
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            };

            if (settings.HasBaseUrl)
            {
                // Verbatim override: a URL with no {site} placeholder is used as-is.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
                options.Server.Production.Eu.Site = settings.Subdomain!;
            }

            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddSingleton<KeyedConverge>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }
}

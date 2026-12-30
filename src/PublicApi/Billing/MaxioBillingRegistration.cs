using System;
using System.Collections.Generic;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioBillingRegistration
{
    /// <summary>
    /// The deployment variables the task environment provides, mapped onto the <c>Maxio:</c> keys. They are
    /// added as the LOWEST-precedence source, so any <c>Maxio:*</c> value from appsettings, user-secrets,
    /// <c>Maxio__*</c> environment variables or the command line wins over them.
    /// </summary>
    private static readonly (string Variable, string Key)[] EnvironmentAliases =
    {
        ("MAXIO_API_KEY", "Maxio:ApiKey"),
        ("MAXIO_SITE_SUBDOMAIN", "Maxio:Subdomain"),
        ("MAXIO_DEFAULT_PRODUCT_FAMILY", "Maxio:ProductFamilyHandle"),
        ("MAXIO_ENVIRONMENT", "Maxio:Environment"),
    };

    public static void AddMaxioEnvironmentAliases(this IConfigurationManager configuration)
    {
        var data = new Dictionary<string, string?>();
        foreach (var (variable, key) in EnvironmentAliases)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
                data[key] = value;
        }
        if (data.Count > 0)
            configuration.Sources.Insert(0, new MemoryConfigurationSource { InitialData = data });
    }

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();   // a missing/blank credential stops the host at boot, not on the first request

        // Registered BEFORE AddMaxioAdvancedBillingClient, whose TryAddSingleton then leaves ours in place.
        // Built once, on first resolve, from the validated settings: a rotated key needs a restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = settings.IsEuEnvironment ? ServerEnvironment.Eu : ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey!.Trim(),
                    Password = "x",   // Maxio's documented fixed password for API-key auth
                },
                Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds),   // per attempt; CallScope bounds the whole request
                Retry = new RetryOptions { MaxRetries = settings.MaxRetries },     // POSTs are still never resent on 5xx/transport faults
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            };
            // Explicit logger factory (disarms the SDK's MAXIO_ADVANCED_BILLING_LOG switch); bodies and headers
            // stay out of the logs — the customer create carries name and e-mail.
            options.Logging = options.Logging with
            {
                LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
            };

            ConfigureServer(options, settings);

            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        // The SDK's named HttpClient (infinite HttpClient.Timeout; options.Timeout is the per-attempt bound).
        // The client is a singleton, so recycle pooled connections to pick up DNS changes.
        services.AddMaxioAdvancedBillingClient()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<IPlanCatalog, MaxioPlanCatalog>();
        services.AddSingleton<IMaxioSiteProfile, MaxioSiteProfile>();
        services.AddScoped<ISubscriberResolver, SubscriberResolver>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionService>();
        return services;
    }

    private static void ConfigureServer(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim().TrimEnd('/');
        var site = settings.Subdomain?.Trim();

        if (settings.IsEuEnvironment)
        {
            if (!string.IsNullOrEmpty(site)) options.Server.Production.Eu.Site = site;
            if (baseUrl is not null) options.Server.Production.Eu.BaseUrl = baseUrl;   // verbatim override
        }
        else
        {
            if (!string.IsNullOrEmpty(site)) options.Server.Production.Us.Site = site;
            if (baseUrl is not null) options.Server.Production.Us.BaseUrl = baseUrl;   // verbatim override
        }
    }
}

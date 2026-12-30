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

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout for one HTTP attempt to Maxio. The whole-call budget is in <see cref="MaxioSubscriptionBillingService"/>.</summary>
    public static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(10);

    private static readonly (string EnvironmentVariable, string Key)[] EnvironmentAliases =
    {
        ("MAXIO_API_KEY", "Maxio:ApiKey"),
        ("MAXIO_SITE_SUBDOMAIN", "Maxio:Subdomain"),
        ("MAXIO_DEFAULT_PRODUCT_FAMILY", "Maxio:ProductFamilyHandle"),
    };

    /// <summary>
    /// Lets a deployment supply the Maxio settings through the provider's conventional environment variable
    /// names. Added as the LOWEST-priority source, so user-secrets, appsettings, <c>Maxio__*</c> environment
    /// variables and command-line values all win over it.
    /// </summary>
    public static void AddMaxioEnvironmentVariableAliases(this IConfigurationBuilder configuration)
    {
        var values = new Dictionary<string, string?>();
        foreach (var (variable, key) in EnvironmentAliases)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                values[key] = value;
            }
        }

        if (values.Count > 0)
        {
            configuration.Sources.Insert(0, new MemoryConfigurationSource { InitialData = values });
        }
    }

    /// <summary>
    /// Registers the Maxio settings (validated at startup), the SDK client (one long-lived singleton) and
    /// the subscription billing services.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // Our own registration of the client wins over the SDK's TryAddSingleton, so the options can be
        // built from the validated IOptions<MaxioSettings>. It is built from the SDK's own named HttpClient,
        // so the transport configured below (and any test stub chained onto that name) applies to it.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = BuildClientOptions(settings, sp.GetRequiredService<ILoggerFactory>(),
                sp.GetService<TimeProvider>() ?? TimeProvider.System);
            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddMaxioAdvancedBillingClient()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client is a process-lifetime singleton: recycle pooled connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddScoped<IBillingAccountResolver, BillingAccountResolver>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    public static MaxioAdvancedBillingClientOptions BuildClientOptions(MaxioSettings settings, ILoggerFactory loggerFactory, TimeProvider timeProvider)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials
            {
                Username = settings.ApiKey!.Trim(),
                Password = "x",
            },
            Timeout = PerAttemptTimeout,
            TimeProvider = timeProvider,
            Logging = new LoggingOptions
            {
                // Assigned explicitly: this also disarms the SDK's MAXIO_ADVANCED_BILLING_LOG variable.
                LoggerFactory = loggerFactory,
                // Customer create bodies carry e-mail and names — never log request bodies or headers.
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
            },
        };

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

        return options;
    }
}

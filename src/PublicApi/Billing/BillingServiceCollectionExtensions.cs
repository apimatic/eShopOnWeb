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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>Per-attempt bound for one Maxio HTTP attempt (the SDK default of 100 s is far too long for a request path).</summary>
    internal static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Maps the deployment's <c>MAXIO_*</c> environment variables onto the <c>Maxio:</c> keys as the
    /// LOWEST-priority configuration source, so user-secrets, appsettings and <c>Maxio__*</c> variables all
    /// override them. Only variable names live here — values are read at runtime.
    /// </summary>
    public static void AddMaxioEnvironmentVariableFallback(this IConfigurationBuilder configuration)
    {
        var map = new Dictionary<string, string>
        {
            ["MAXIO_API_KEY"] = "Maxio:ApiKey",
            ["MAXIO_SITE_SUBDOMAIN"] = "Maxio:Subdomain",
            ["MAXIO_DEFAULT_PRODUCT_FAMILY"] = "Maxio:ProductFamilyHandle",
        };

        var data = new Dictionary<string, string?>();
        foreach (var (variable, key) in map)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                data[key] = value;
            }
        }

        if (data.Count > 0)
        {
            configuration.Sources.Insert(0, new MemoryConfigurationSource { InitialData = data });
        }
    }

    /// <summary>
    /// Registers the Maxio Advanced Billing client and the subscription billing service. The host refuses
    /// to start when a required <c>Maxio:</c> setting is missing or blank.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart();

        // The configure callback runs once, when the singleton client is first resolved; the options it
        // builds are captured for the process lifetime, so a rotated API key takes effect on restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();

                options.Environment = ServerEnvironment.Us;
                options.BasicAuth = new BasicAuthCredentials
                {
                    // Maxio Basic auth: the API key is the username, the password is the literal "x".
                    Username = settings.ApiKey?.Trim() ?? string.Empty,
                    Password = "x",
                };

                if (!string.IsNullOrWhiteSpace(settings.Subdomain))
                {
                    options.Server.Production.Us.Site = settings.Subdomain.Trim();
                    options.Server.Production.Eu.Site = settings.Subdomain.Trim();
                }

                if (settings.HasBaseUrlOverride)
                {
                    // Maxio:BaseUrl is used verbatim as the API base address.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!.Trim();
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl!.Trim();
                }

                options.Timeout = PerAttemptTimeout;
                options.Retry = new RetryOptions(); // defaults: GETs retried; POSTs only on 408/425/429/503

                // Customer creation carries personal data: never log request bodies or headers. The
                // LoggerFactory is filled from the container, which also disarms MAXIO_ADVANCED_BILLING_LOG.
                options.Logging = new LoggingOptions
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton over one HttpClient: recycle pooled connections so DNS
                // changes on Maxio's side are picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        return services;
    }
}

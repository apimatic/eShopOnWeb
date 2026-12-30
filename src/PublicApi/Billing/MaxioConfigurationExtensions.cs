using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioConfigurationExtensions
{
    /// <summary>
    /// The environment variables the Maxio credentials are delivered in, and the <c>Maxio:</c> key each one
    /// fills. Added as the LOWEST-priority configuration source, so user-secrets, appsettings and
    /// <c>Maxio__*</c> variables always win; it only fills keys nothing else supplies.
    /// </summary>
    private static readonly (string Variable, string Key)[] EnvironmentFallbacks =
    [
        ("MAXIO_API_KEY", $"{MaxioSettings.SectionName}:{nameof(MaxioSettings.ApiKey)}"),
        ("MAXIO_SITE_SUBDOMAIN", $"{MaxioSettings.SectionName}:{nameof(MaxioSettings.Subdomain)}"),
        ("MAXIO_DEFAULT_PRODUCT_FAMILY", $"{MaxioSettings.SectionName}:{nameof(MaxioSettings.ProductFamilyHandle)}"),
    ];

    /// <summary>Per-attempt bound on one HTTP exchange with Maxio. The whole-call budget lives in the service.</summary>
    internal static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(20);

    public static IConfigurationBuilder AddMaxioEnvironmentFallback(this IConfigurationBuilder configuration)
    {
        var values = EnvironmentFallbacks
            .Select(f => (f.Key, Value: Environment.GetEnvironmentVariable(f.Variable)))
            .Where(f => !string.IsNullOrWhiteSpace(f.Value))
            .ToDictionary(f => f.Key, f => f.Value);

        if (values.Count > 0)
        {
            configuration.Sources.Insert(0, new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource { InitialData = values });
        }
        return configuration;
    }

    /// <summary>
    /// Registers the Maxio Advanced Billing client and the subscription billing service. The host refuses to
    /// start when a required <c>Maxio:</c> setting is missing (<c>ValidateOnStart</c>).
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();

        // The SDK runs this callback once, when the singleton client is first resolved, so the settings are
        // captured for the process lifetime: a rotated API key takes effect on restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                var validation = new MaxioSettingsValidator().Validate(null, settings);
                if (validation.Failed)
                {
                    throw new OptionsValidationException(MaxioSettings.SectionName, typeof(MaxioSettings), validation.Failures);
                }

                ConfigureClient(options, settings);
            })
            // The SDK holds one HttpClient for the process lifetime; recycle pooled connections so DNS changes
            // on Maxio's side are picked up without a restart.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    internal static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // Maxio API keys authenticate as the Basic username; the password is the literal "x".
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };

        options.Environment = ServerEnvironment.Us;
        options.Server.Production.Us.Site = settings.Subdomain!;
        options.Server.Production.Eu.Site = settings.Subdomain!;
        if (settings.HasBaseUrlOverride)
        {
            // Used verbatim. Set on both environments: only the selected environment's slot is read.
            options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
            options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
        }

        options.Timeout = AttemptTimeout;
        // GET/DELETE may be re-sent on transient failures. POST stays out of IdempotentMethods; the
        // charge-bearing POSTs additionally run with MaxRetries = 0 and are reconciled by Converge.
        options.Retry = new RetryOptions { MaxRetries = 2 };
        // Customer e-mail and names travel in JSON bodies: never log bodies. LoggerFactory is filled from the
        // container by AddMaxioAdvancedBillingClient, which also disarms the MAXIO_ADVANCED_BILLING_LOG override.
        options.Logging = options.Logging with { LogRequestBody = false };
    }
}

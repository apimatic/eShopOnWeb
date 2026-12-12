using System;
using System.Collections.Generic;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// The deployment environment variables and the <c>Maxio:</c> key each one supplies.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> EnvironmentVariableMap = new Dictionary<string, string>
    {
        ["MAXIO_API_KEY"] = "Maxio:ApiKey",
        ["MAXIO_SITE_SUBDOMAIN"] = "Maxio:Subdomain",
        ["MAXIO_DEFAULT_PRODUCT_FAMILY"] = "Maxio:ProductFamilyHandle",
    };

    /// <summary>
    /// Maps the MAXIO_* deployment variables onto the <c>Maxio:</c> keys (the default environment-variable
    /// provider only understands <c>Maxio__ApiKey</c>-style names). Only variables that are set and non-blank
    /// are mapped; sources added later (e.g. <c>Maxio__ApiKey</c>, test overrides) still win.
    /// </summary>
    public static IConfigurationBuilder AddMaxioEnvironmentVariables(this IConfigurationBuilder configuration)
    {
        var mapped = new Dictionary<string, string?>();
        foreach (var (variable, key) in EnvironmentVariableMap)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                mapped[key] = value;
            }
        }

        return mapped.Count == 0 ? configuration : configuration.AddInMemoryCollection(mapped);
    }

    /// <summary>
    /// Registers the Maxio Advanced Billing client and the subscription services. The host refuses to start
    /// when a required <c>Maxio:</c> setting is missing (ValidateOnStart).
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The SDK's own named HttpClient (infinite HttpClient.Timeout; options.Timeout bounds each attempt).
        // The client below is a singleton that holds this HttpClient for the process lifetime, so the pool
        // must recycle connections on a timer to pick up DNS changes.
        services.AddMaxioAdvancedBillingClient()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        // Registered after AddMaxioAdvancedBillingClient so this registration (built from validated
        // IOptions<MaxioSettings>) is the one resolved. Options are built once, on first resolution:
        // a rotated API key takes effect after a process restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var httpClient = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            var options = BuildClientOptions(settings, sp.GetRequiredService<ILoggerFactory>());
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddScoped<MaxioBillingGateway>();
        services.AddScoped<SubscriptionPlanCatalog>();
        services.AddScoped<BillingClaimStore>();
        services.AddScoped<SubscriptionService>();
        services.AddSingleton(TimeProvider.System);

        return services;
    }

    public static MaxioAdvancedBillingClientOptions BuildClientOptions(MaxioSettings settings, ILoggerFactory loggerFactory)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            // Set explicitly so the SDK never falls back to its own environment variables.
            BasicAuth = new BasicAuthCredentials
            {
                Username = settings.ApiKey!,
                Password = "x", // documented: the password half of Maxio Basic auth is the literal "x"
            },
            Timeout = settings.AttemptTimeout,
            // Default retry policy (GETs on 408/425/429/5xx/transport; POSTs only on 408/425/429/503) with a
            // configurable count. The two POSTs in scope override this per call with MaxRetries = 0.
            Retry = new RetryOptions { MaxRetries = settings.ReadMaxRetries },
            Logging = new LoggingOptions
            {
                // Assigned explicitly: disarms the MAXIO_ADVANCED_BILLING_LOG switch. Customer bodies carry
                // personal data (name, email), so bodies and headers are never logged.
                LoggerFactory = loggerFactory,
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
            },
        };

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            // Verbatim override of the derived host (both regions, so the override holds whichever is selected).
            options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
            options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
        }

        if (!string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
        }

        return options;
    }
}

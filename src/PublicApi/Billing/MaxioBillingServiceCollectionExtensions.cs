using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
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
    /// <summary>Name of the <see cref="HttpClient"/> the Maxio SDK client is built on (tests swap its primary handler).</summary>
    public const string HttpClientName = "MaxioAdvancedBilling";

    /// <summary>
    /// Maps the deployment's MAXIO_* environment variables onto the <c>Maxio:</c> keys, at the LOWEST precedence,
    /// so an explicit <c>Maxio:*</c> value (user-secrets, <c>Maxio__ApiKey</c>, a secret store) always wins.
    /// Only variable names live here; values are read from the process environment at start-up.
    /// </summary>
    public static IConfigurationBuilder AddMaxioEnvironmentAliases(this IConfigurationBuilder configuration)
    {
        var aliases = new Dictionary<string, string>
        {
            ["MAXIO_API_KEY"] = "Maxio:ApiKey",
            ["MAXIO_SITE_SUBDOMAIN"] = "Maxio:Subdomain",
            ["MAXIO_DEFAULT_PRODUCT_FAMILY"] = "Maxio:ProductFamilyHandle",
        };

        var data = new Dictionary<string, string?>();
        foreach (var (variable, key) in aliases)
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

        return configuration;
    }

    /// <summary>
    /// Registers the Maxio Advanced Billing client and the subscription billing service.
    /// The host refuses to start when a required <c>Maxio:</c> setting is missing or blank.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, httpClient => httpClient.Timeout = Timeout.InfiniteTimeSpan) // options.Timeout bounds each attempt
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5), // the SDK client is a long-lived singleton: recycle connections for DNS changes
            });

        // Options are built once, when the client is first resolved; a rotated API key takes effect after a restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = BuildClientOptions(settings, sp.GetRequiredService<ILoggerFactory>(), sp.GetService<TimeProvider>());
            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    internal static MaxioAdvancedBillingClientOptions BuildClientOptions(MaxioSettings settings, ILoggerFactory loggerFactory, TimeProvider? timeProvider)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials
            {
                Username = settings.ApiKey!.Trim(), // Maxio: the API key is the Basic username ...
                Password = "x",                      // ... and the password is the literal "x"
            },
            Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds),
            // Assigned explicitly: keeps logging in the host's pipeline and disables the SDK's
            // MAXIO_ADVANCED_BILLING_LOG switch. Bodies carry personal data (name/email) — never logged.
            Logging = new LoggingOptions
            {
                LoggerFactory = loggerFactory,
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
            },
            TimeProvider = timeProvider ?? TimeProvider.System,
        };

        if (!string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            options.Server.Production.Us.Site = settings.Subdomain.Trim();
        }

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            // Override used verbatim on the environment the client selects (Us).
            options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
        }

        return options;
    }
}

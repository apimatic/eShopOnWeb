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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioConfigurationExtensions
{
    /// <summary>
    /// Maps the deployment's MAXIO_* environment variables onto the <c>Maxio:</c> keys.
    /// Added as the LOWEST-priority source, so appsettings, user-secrets and <c>Maxio__*</c>
    /// variables all override it. Only the variable names live here — never their values.
    /// </summary>
    public static IConfigurationBuilder AddMaxioEnvironmentVariables(this IConfigurationBuilder builder)
    {
        var map = new Dictionary<string, string>
        {
            ["MAXIO_API_KEY"] = "Maxio:ApiKey",
            ["MAXIO_SITE_SUBDOMAIN"] = "Maxio:Subdomain",
            ["MAXIO_DEFAULT_PRODUCT_FAMILY"] = "Maxio:ProductFamilyHandle",
            ["MAXIO_ENVIRONMENT"] = "Maxio:Environment",
        };
        var values = map
            .Select(kv => (Key: kv.Value, Value: System.Environment.GetEnvironmentVariable(kv.Key)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Value))
            .ToDictionary(x => x.Key, x => (string?)x.Value);

        if (values.Count > 0)
        {
            builder.Sources.Insert(0, new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource { InitialData = values });
        }
        return builder;
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Name of the dedicated HttpClient pipeline used by the Maxio SDK client.</summary>
    public const string HttpClientName = "Maxio.AdvancedBilling";

    /// <summary>
    /// Registers the Maxio Advanced Billing client (one long-lived singleton), the billing service and
    /// fail-fast validation of the <c>Maxio:</c> settings (checked at host start, not on first request).
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.AddHttpClient(HttpClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan) // options.Timeout bounds each attempt
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton holding one HttpClient: recycle pooled connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            })
            .SetHandlerLifetime(System.Threading.Timeout.InfiniteTimeSpan);

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value; // validated at startup
            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, BuildClientOptions(settings, sp.GetRequiredService<ILoggerFactory>()));
        });

        services.AddSingleton<Converge>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    /// <summary>Builds the SDK options once, before the client is constructed.</summary>
    public static MaxioAdvancedBillingClientOptions BuildClientOptions(MaxioSettings settings, ILoggerFactory loggerFactory)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = settings.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us,
            // Per ATTEMPT. The whole-request bound is the budget token in MaxioSubscriptionBillingService.
            Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds),
            BasicAuth = new BasicAuthCredentials
            {
                // Maxio: the API key is the Basic username; the password is the literal "x".
                Username = settings.ApiKey!.Trim(),
                Password = "x",
            },
            // Set explicitly: request bodies carry personal data (name, email). An explicit factory also
            // disables the SDK's MAXIO_ADVANCED_BILLING_LOG override, so body logging cannot be switched on from outside.
            Logging = new LoggingOptions
            {
                LoggerFactory = loggerFactory,
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
            },
        };

        // Configure the server of the environment selected above — the other one is never read.
        var hasBaseUrl = !string.IsNullOrWhiteSpace(settings.BaseUrl);
        if (settings.IsEu)
        {
            if (hasBaseUrl) options.Server.Production.Eu.BaseUrl = settings.BaseUrl!; // verbatim
            else options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
        }
        else
        {
            if (hasBaseUrl) options.Server.Production.Us.BaseUrl = settings.BaseUrl!; // verbatim
            else options.Server.Production.Us.Site = settings.Subdomain!.Trim();
        }
        return options;
    }
}

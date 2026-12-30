using System;
using System.Collections.Generic;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>The plain environment variables the Maxio credentials arrive in, and the key each one feeds.</summary>
    private static readonly (string Variable, string Key)[] EnvironmentFallbacks =
    {
        ("MAXIO_API_KEY", "Maxio:ApiKey"),
        ("MAXIO_SITE_SUBDOMAIN", "Maxio:Subdomain"),
        ("MAXIO_DEFAULT_PRODUCT_FAMILY", "Maxio:ProductFamilyHandle"),
        ("MAXIO_ENVIRONMENT", "Maxio:Environment"),
    };

    /// <summary>
    /// Maps the <c>MAXIO_*</c> environment variables onto their <c>Maxio:</c> keys as the lowest-precedence
    /// configuration source: user-secrets, <c>Maxio__*</c> environment variables, appsettings and the command line
    /// all win over them.
    /// </summary>
    public static IConfigurationBuilder AddMaxioEnvironmentFallbacks(this IConfigurationBuilder configuration)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (variable, key) in EnvironmentFallbacks)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
                values[key] = value;
        }

        if (values.Count > 0)
            configuration.Sources.Insert(0, new MemoryConfigurationSource { InitialData = values });
        return configuration;
    }

    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing. The host refuses to start when a
    /// required <c>Maxio:</c> setting is missing (<see cref="MaxioSettingsValidator"/>).
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.AddMemoryCache();
        services.AddSingleton<Converge>();
        services.AddSingleton<MaxioRequestGate>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        // The SDK client is a singleton: its options are built once, when it is first resolved, so a rotated
        // API key takes effect after a restart. Validation above has already refused to start without one.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
                ConfigureClient(options, settings);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK holds one HttpClient for the process lifetime; recycle connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        return services;
    }

    internal static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        var environment = MaxioEnvironment.TryParse(settings.Environment) ?? ServerEnvironment.Us;
        options.Environment = environment;

        // Server options are per environment; only the one selected above is ever read.
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            var baseUrl = settings.BaseUrl.Trim();   // used verbatim
            if (environment == ServerEnvironment.Eu) options.Server.Production.Eu.BaseUrl = baseUrl;
            else options.Server.Production.Us.BaseUrl = baseUrl;
        }
        else
        {
            var site = settings.Subdomain?.Trim() ?? string.Empty;
            if (environment == ServerEnvironment.Eu) options.Server.Production.Eu.Site = site;
            else options.Server.Production.Us.Site = site;
        }

        // Maxio Basic auth: the API key is the user name, the password is the literal "x".
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey ?? string.Empty, Password = "x" };

        options.Timeout = settings.RequestTimeout;              // per attempt; the whole operation is bounded by OperationBudget
        options.Retry = new RetryOptions { MaxRetries = 2 };    // POST is only resent on 408/425/429/503; PUT/DELETE calls opt out per call

        // Customer creation carries name and e-mail: never log request bodies or headers.
        options.Logging = options.Logging with
        {
            LogRequestBody = false,
            LogRequestHeaders = false,
            LogResponseHeaders = false,
        };
    }
}

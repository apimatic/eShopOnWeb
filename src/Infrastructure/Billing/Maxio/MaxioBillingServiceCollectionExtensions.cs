using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout for every Maxio call (reads keep the SDK's retries; writes get one attempt).</summary>
    public static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Registers <see cref="ISubscriptionBillingService"/> backed by Maxio Advanced Billing. Settings are bound from the
    /// <c>Maxio</c> section and validated when the host starts: a missing key stops the app from starting.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart();

        services.AddSingleton<MaxioConcurrencyGate>();
        services.AddTransient<MaxioConcurrencyLimitHandler>();
        services.AddSingleton<KeyedTurns>();

        // The SDK client is a singleton built on first resolve; the options below are captured then, so a rotated
        // API key takes effect on the next process restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
                ConfigureClient(options, settings);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK holds one HttpClient for the process lifetime: recycle pooled connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            })
            .AddHttpMessageHandler<MaxioConcurrencyLimitHandler>();

        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    /// <summary>Applies <paramref name="settings"/> to the SDK options. Public so tests build the client exactly as the app does.</summary>
    public static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // Always set in code, so the SDK's MAXIO_ADVANCED_BILLING_BASIC_AUTH_* environment fallback can never
        // supply a different site's key. Maxio: username = API key, password = "x".
        options.BasicAuth = new BasicAuthCredentials
        {
            Username = settings.ApiKey ?? string.Empty,
            Password = "x",
        };

        options.Environment = ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            // Verbatim override of the base address (both environments, so it applies whichever one is selected).
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
        }
        else
        {
            options.Server.Production.Us.Site = settings.Subdomain ?? string.Empty;
            options.Server.Production.Eu.Site = settings.Subdomain ?? string.Empty;
        }

        options.Timeout = PerAttemptTimeout;
        // Customer names and emails travel in request bodies: never log bodies.
        options.Logging = options.Logging with { LogRequestBody = false };
    }
}

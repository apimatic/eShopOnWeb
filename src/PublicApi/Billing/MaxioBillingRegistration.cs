using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioBillingRegistration
{
    /// <summary>
    /// Registers Maxio-backed subscription billing: validated settings (the host refuses to start without them),
    /// the SDK client (one long-lived singleton over the SDK's own named HttpClient) and <see cref="ISubscriptionBillingService"/>.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();

        // The configure callback runs once, when the client is first resolved; the options are captured in the
        // singleton, so a rotated API key takes effect on the next process start.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                var failures = MaxioSettingsValidator.Collect(settings);
                if (failures.Count > 0)
                {
                    throw new OptionsValidationException(MaxioSettings.SectionName, typeof(MaxioSettings), failures);
                }

                ApplyTo(options, settings);
            })
            // The client is a singleton holding one HttpClient for the process lifetime: recycle pooled
            // connections so DNS changes on Maxio's side are picked up.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<KeyedTurns>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    public static void ApplyTo(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // Set in code so the SDK never falls back to its own MAXIO_ADVANCED_BILLING_BASIC_AUTH_* variables.
        // Maxio's Basic scheme: user name = API key, password = the literal "x".
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };

        if (settings.HasBaseUrlOverride)
        {
            // Verbatim override: written to both environment nodes, so it applies whichever environment is selected.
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

        options.Environment = ParseEnvironment(settings.Environment) ?? ServerEnvironment.Default();

        // Per attempt. Each call is also bounded as a whole by a budget token in MaxioSubscriptionBillingService.
        options.Timeout = settings.AttemptTimeout;

        // Customer create bodies carry personal data (email, name): never log bodies or headers.
        options.Logging = options.Logging with
        {
            LogRequestBody = false,
            LogRequestHeaders = false,
            LogResponseHeaders = false,
        };
    }

    internal static ServerEnvironment? ParseEnvironment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim().ToUpperInvariant() switch
        {
            "US" => ServerEnvironment.Us,
            "EU" => ServerEnvironment.Eu,
            _ => null,
        };
    }
}

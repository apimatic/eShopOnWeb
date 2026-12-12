using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers recurring-subscription billing backed by Maxio Advanced Billing, configured from the
    /// <c>Maxio:</c> section. The host refuses to start when a required setting is missing or blank.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>());

        // The SDK registers one long-lived client (singleton). Its options are built once, when the client
        // is first resolved — a rotated API key takes effect after a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
                ConfigureClient(options, settings);
            })
            // The client holds its HttpClient for the process lifetime: recycle pooled connections so DNS
            // changes (provider fail-over) are picked up.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.TryAddSingleton<Converge>();
        services.TryAddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    internal static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        options.BasicAuth = new BasicAuthCredentials
        {
            // Maxio: the user name is the API key, the password is the literal "x".
            Username = settings.ApiKey?.Trim() ?? string.Empty,
            Password = "x",
        };

        options.Environment = settings.IsEuEnvironment ? ServerEnvironment.Eu : ServerEnvironment.Us;

        var subdomain = settings.Subdomain?.Trim();
        if (!string.IsNullOrEmpty(subdomain))
        {
            options.Server.Production.Us.Site = subdomain;
            options.Server.Production.Eu.Site = subdomain;
        }

        if (settings.HasBaseUrl)
        {
            // Explicit override: used verbatim instead of the subdomain-derived address (set on both
            // environments so it applies whichever one is selected).
            var baseUrl = settings.BaseUrl!.Trim();
            options.Server.Production.Us.BaseUrl = baseUrl;
            options.Server.Production.Eu.BaseUrl = baseUrl;
        }

        // Per attempt; whole-call budgets are enforced by MaxioSubscriptionBillingService.
        options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds);

        // Customer creation carries personal data: never log bodies or headers (these are the defaults —
        // stated explicitly so nobody flips them on by accident). The DI extension supplies the host's
        // ILoggerFactory, which also disables the SDK's MAXIO_ADVANCED_BILLING_LOG environment switch.
        options.Logging = options.Logging with
        {
            LogRequestBody = false,
            LogRequestHeaders = false,
            LogResponseHeaders = false,
        };
    }
}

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
    /// <summary>
    /// Per-attempt timeout for Maxio calls. Whole-call budgets live in <see cref="MaxioSubscriptionBillingService"/>.
    /// </summary>
    internal static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Registers Maxio-backed subscription billing: validated settings (the host refuses to start without
    /// them), the Maxio SDK client (one long-lived singleton) and <see cref="ISubscriptionBillingService"/>.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Runs once, when the client is first resolved; the settings were validated at startup.
                // A rotated API key therefore takes effect after a restart.
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey!.Trim(),
                    Password = "x",
                };

                options.Environment = settings.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us;

                if (!string.IsNullOrWhiteSpace(settings.Subdomain))
                {
                    options.Server.Production.Us.Site = settings.Subdomain.Trim();
                    options.Server.Production.Eu.Site = settings.Subdomain.Trim();
                }

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Used verbatim instead of the subdomain-derived host.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl.Trim();
                }

                options.Timeout = PerAttemptTimeout;

                // Customer creation carries names and email: never log request bodies. The DI container's
                // logger factory is used, which also disarms the SDK's logging environment variable.
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton holding one HttpClient; recycle pooled connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<KeyedTurns>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        return services;
    }
}

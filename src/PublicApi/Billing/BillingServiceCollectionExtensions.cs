using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout for one Maxio HTTP attempt (the SDK default of 100 s is far too long for a request path).</summary>
    public static readonly TimeSpan MaxioAttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Registers the Maxio client and the subscription-billing services. The host refuses to start when
    /// the <c>Maxio:</c> settings are incomplete (see <see cref="MaxioSettingsValidator"/>).
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>());
        services.TryAddSingleton(TimeProvider.System);

        // The SDK runs this callback once, when the singleton client is first resolved: a rotated API key
        // takes effect on process restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();

                // Credentials come only from the Maxio: section (validated at startup), never from the SDK's
                // own environment-variable fallback. Maxio's Basic-auth password is the literal "x".
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };

                // Maxio has no separate sandbox environment: a sandbox is its own site, selected by subdomain.
                options.Environment = ServerEnvironment.Us;
                if (!string.IsNullOrWhiteSpace(settings.Subdomain))
                {
                    options.Server.Production.Us.Site = settings.Subdomain.Trim();
                }
                if (settings.HasBaseUrlOverride)
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!.Trim();
                }

                options.Timeout = MaxioAttemptTimeout;

                // Customer create bodies carry personal data: never log bodies or headers.
                options.Logging = options.Logging with
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton holding one HttpClient: recycle pooled connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<IBillingGateway, MaxioBillingGateway>();
        services.AddScoped<IBillingClaimStore, BillingClaimStore>();
        services.AddScoped<BillingClaimSettler>();
        services.AddScoped<ISubscriptionBillingService, SubscriptionBillingService>();
        services.AddHostedService<BillingClaimReconciler>();

        return services;
    }
}

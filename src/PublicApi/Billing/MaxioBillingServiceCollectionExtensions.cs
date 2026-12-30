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

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>Per-attempt bound on one Maxio HTTP call. The whole-operation budget lives in the service.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing: validated <see cref="MaxioSettings"/>
    /// (the host refuses to start when one is missing), one long-lived SDK client, and the billing service.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>());

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Runs once, when the client is first resolved (after ValidateOnStart has passed). The options are
                // captured by the singleton client: a rotated API key takes effect on the next process restart.
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();

                options.Environment = ServerEnvironment.Us;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Verbatim override; it sits on the options object of the environment selected above.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                }

                // Maxio Basic auth: the API key is the user name, the password is the literal "x".
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                options.Timeout = AttemptTimeout;
                // Logging: the DI extension assigns the host's ILoggerFactory (so MAXIO_ADVANCED_BILLING_LOG is inert);
                // LogRequestBody stays at its default (off) — customer bodies carry personal data.
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton holding one HttpClient: recycle pooled connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.TryAddSingleton<KeyedTurns>();
        services.AddMemoryCache();
        services.TryAddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        return services;
    }
}

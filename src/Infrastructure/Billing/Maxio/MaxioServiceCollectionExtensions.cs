using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt bound on one Maxio HTTP attempt. The whole request is bounded by the service's budget.</summary>
    public static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Registers recurring-subscription billing with Maxio Advanced Billing as the system of record: validated
    /// <see cref="MaxioSettings"/> (the host refuses to start without them), the SDK client, the gateway, the
    /// enrollment claim store and <see cref="ISubscriptionService"/>.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>().Bind(section).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>());

        // The SDK runs this callback once, when the singleton client is first resolved; a rotated key therefore
        // takes effect on the next process start. Startup validation above has already guaranteed the values.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();

                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey?.Trim() ?? string.Empty,
                    Password = "x", // Maxio Basic auth: the API key is the user name, the password is the literal "x".
                };

                options.Environment = ServerEnvironment.Us;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain?.Trim() ?? string.Empty;
                }

                options.Timeout = PerAttemptTimeout;
                // Customer creates carry e-mail and names: Logging.LogRequestBody keeps its default (false), and
                // Logging.LoggerFactory is filled from the container by AddMaxioAdvancedBillingClient, so the SDK's
                // MAXIO_ADVANCED_BILLING_LOG environment switch is never armed.
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a process-lifetime singleton; recycle pooled connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new SubscriptionServiceOptions());
        services.AddSingleton<ISubscriptionBillingGateway, MaxioBillingGateway>();
        services.AddScoped<ISubscriptionEnrollmentStore, SubscriptionEnrollmentStore>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}

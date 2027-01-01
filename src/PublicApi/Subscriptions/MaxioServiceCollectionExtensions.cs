using System;
using System.Linq;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Core.Hooks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client (one singleton) and the subscription service. Settings come from the
    /// "Maxio:" section; a missing ApiKey / ProductFamilyHandle / Subdomain stops the host from starting.
    /// The client is built once when first resolved, so a rotated key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Read here (not from DI scopes): the callback runs once, when the client is first resolved.
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(20);   // per attempt; the total is bounded by the service
                options.Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();   // used verbatim
                else
                    options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                options.Logging = new LoggingOptions
                {
                    LoggerFactory = NullLoggerFactory.Instance, // set explicitly: MAXIO_ADVANCED_BILLING_LOG can never force body logging
                    LogRequestBody = false
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}

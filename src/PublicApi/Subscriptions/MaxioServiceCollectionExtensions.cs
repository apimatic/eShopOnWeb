using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio SDK client (one long-lived instance) and the subscription service.
    /// Settings come from the "Maxio" section only; the host refuses to start when they are missing.
    /// The options are captured once when the client is first resolved: a rotated key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                options.Environment = ServerEnvironment.Us;
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!.Trim(), Password = "x" };
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                    options.Server.Production.Us.BaseUrl = s.BaseUrl.Trim();   // verbatim override
                else
                    options.Server.Production.Us.Site = s.Subdomain!.Trim();

                options.Timeout = TimeSpan.FromSeconds(10);                    // per attempt
                options.Retry = new RetryOptions { MaxRetries = 2 };           // reads only; writes pass MaxRetries = 0
                options.Logging = new LoggingOptions
                {
                    // LoggerFactory is filled from the host by AddMaxioAdvancedBillingClient, which disables the
                    // MAXIO_ADVANCED_BILLING_LOG switch; bodies and headers are never logged.
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        services.AddScoped<SubscriberResolver>();
        return services;
    }
}

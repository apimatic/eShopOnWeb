using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client (one long-lived instance; the options are captured when it is first resolved,
    /// so a rotated API key needs a restart) and the subscription service. Throws at startup on missing settings.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();

        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(10);               // per attempt; the call budget bounds the whole call
                options.Retry = new RetryOptions { MaxRetries = 2 };      // reads only: every write passes a retries-off RequestOptions
                options.Logging = new LoggingOptions { LogRequestBody = false };                  // bodies carry customer PII

                var isEu = string.Equals(settings.Environment, "eu", StringComparison.OrdinalIgnoreCase);
                options.Environment = isEu ? ServerEnvironment.Eu : ServerEnvironment.Us;

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Verbatim override: only the selected environment's template is read.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                    options.Server.Production.Eu.Site = settings.Subdomain!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<SubscriptionLocks>();
        services.AddSingleton<ISubscriptionService, SubscriptionService>();
        services.AddScoped<CallerResolver>();
        return services;
    }
}

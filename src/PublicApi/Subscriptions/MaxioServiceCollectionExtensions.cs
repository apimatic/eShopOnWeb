using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Net.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        // Fail fast: the host refuses to start when a required Maxio setting is missing or blank.
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Runs once, when the singleton client is first resolved: a rotated key needs a restart.
                var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey, Password = "x" };
                options.Environment = ServerEnvironment.Us;
                options.Server.Production.Us.Site = s.Subdomain;
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                    options.Server.Production.Us.BaseUrl = s.BaseUrl; // verbatim override
                options.Timeout = TimeSpan.FromSeconds(10);          // per attempt; whole-call budget lives in the service
                options.Retry = new RetryOptions { MaxRetries = 2 }; // reads; writes pass retries-off per call
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}

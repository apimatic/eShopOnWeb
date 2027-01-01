using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        // Host refuses to start when a required Maxio setting is missing/blank.
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .Validate(MaxioOptions.IsValid,
                "Maxio configuration is incomplete: Maxio:ApiKey and Maxio:ProductFamilyHandle are required, " +
                "plus Maxio:Subdomain unless Maxio:BaseUrl (absolute URL, no '{site}') is set.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Built once, when the singleton client is first resolved: a rotated key needs a restart.
                var maxio = configuration.GetSection(MaxioOptions.SectionName).Get<MaxioOptions>() ?? new MaxioOptions();
                options.Environment = ServerEnvironment.Us;
                options.BasicAuth = new BasicAuthCredentials { Username = maxio.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole-call budget is in SubscriptionService
                options.Retry = new RetryOptions { MaxRetries = 2 };
                options.Logging = options.Logging with { LogRequestBody = false };

                if (!string.IsNullOrWhiteSpace(maxio.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = maxio.BaseUrl!;
                    options.Server.Production.Eu.BaseUrl = maxio.BaseUrl!;
                }
                else
                {
                    options.Server.Production.Us.Site = maxio.Subdomain!;
                    options.Server.Production.Eu.Site = maxio.Subdomain!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<SubscriptionService>();
        return services;
    }
}

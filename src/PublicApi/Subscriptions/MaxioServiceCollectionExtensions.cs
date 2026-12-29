using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>());

        // The configure callback runs once, when the client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var m = configuration.GetSection(MaxioOptions.SectionName).Get<MaxioOptions>() ?? new MaxioOptions();
                options.BasicAuth = new BasicAuthCredentials { Username = m.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(10);               // per attempt; the call budget is in SubscriptionService
                options.Retry = new RetryOptions { MaxRetries = 2 };       // reads; writes pass Settle.SendOnce
                var eu = string.Equals(m.Environment, "Eu", StringComparison.OrdinalIgnoreCase);
                options.Environment = eu ? ServerEnvironment.Eu : ServerEnvironment.Us;
                if (!string.IsNullOrWhiteSpace(m.BaseUrl))
                {
                    if (eu) options.Server.Production.Eu.BaseUrl = m.BaseUrl; else options.Server.Production.Us.BaseUrl = m.BaseUrl;
                }
                else if (eu) options.Server.Production.Eu.Site = m.Subdomain!;
                else options.Server.Production.Us.Site = m.Subdomain!;
                // Request bodies carry personal data: never log them (and don't let MAXIO_ADVANCED_BILLING_LOG=trace).
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });
        services.TryAddSingleton<Settle>();
        services.TryAddSingleton<SubscriptionService>();
        return services;
    }
}

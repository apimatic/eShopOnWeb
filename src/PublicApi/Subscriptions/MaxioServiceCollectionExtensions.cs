using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, MaxioSettings settings)
    {
        // The client is a singleton built once from these settings: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Validated at startup by ValidateOnStart; the client is first resolved after that.
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey ?? "", Password = "x" };
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                else
                    options.Server.Production.Us.Site = settings.Subdomain ?? "";
                options.Timeout = settings.AttemptTimeout;
                options.Retry = new RetryOptions { MaxRetries = 2 };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });
        services.AddSingleton<Converge>();
        services.AddScoped<IMaxioSubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}

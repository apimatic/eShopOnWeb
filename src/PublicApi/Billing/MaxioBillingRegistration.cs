using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal static class MaxioBillingRegistration
{
    public static void AddMaxioBilling(this IServiceCollection services, IConfigurationSection configuration)
    {
        services.Configure<MaxioOptions>(configuration);
        services.AddScoped<SubscriptionService>();
        services.AddHttpClient<MaxioClient>(client => client.Timeout = TimeSpan.FromSeconds(125))
            .RedactLoggedHeaders(_ => true)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                MaxConnectionsPerServer = 4,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
    }
}

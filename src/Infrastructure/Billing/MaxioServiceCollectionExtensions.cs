using System;
using System.Net.Http;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioServiceCollectionExtensions
{
    // Maxio serves at most 4 concurrent calls per site and queues or refuses the rest.
    private const int MaxConcurrentCalls = 4;

    /// <summary>
    /// Registers Maxio as the billing gateway. Missing settings don't stop the host from starting,
    /// because the rest of the shop works without billing; they are reported when billing is used.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddMemoryCache();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>(client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                MaxConnectionsPerServer = MaxConcurrentCalls,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            .SetHandlerLifetime(System.Threading.Timeout.InfiniteTimeSpan) // one pool, so the limit really is per process
            .RemoveAllLoggers(); // the default ones log query strings, which contain email addresses

        return services;
    }
}

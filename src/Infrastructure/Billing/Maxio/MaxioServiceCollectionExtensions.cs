using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing, configured from the <c>Maxio</c>
    /// section. Missing settings do not prevent the host from starting; subscription operations report
    /// that billing is not configured until they are supplied.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddMemoryCache();
        services.AddSingleton<MaxioRequestGate>();
        services.AddSingleton<SubscriptionRequestCoordinator>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        services.AddHttpClient<ISubscriptionBillingGateway, MaxioBillingGateway>(MaxioBillingGateway.HttpClientName, client =>
            {
                // The gateway applies its own configurable per-call timeout.
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // Never follow a redirect: it would replay the API key to wherever it points.
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = TimeSpan.FromSeconds(10)
            })
            // The default handlers log full request URLs, which here contain customer references.
            .RemoveAllLoggers();

        return services;
    }
}

using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio Advanced Billing as the <see cref="IBillingGateway"/>, configured from the
    /// <c>Maxio</c> configuration section.
    /// </summary>
    /// <remarks>
    /// Settings are deliberately not validated at start-up: the rest of the API keeps working when
    /// billing is not configured, and the subscription endpoints answer 503 until it is.
    /// </remarks>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>().Bind(configuration.GetSection(MaxioOptions.SectionName));
        services.AddMemoryCache();
        services.AddSingleton<MaxioRequestGate>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>(client =>
            {
                // Timeouts are enforced per request by the gateway (Maxio:TimeoutSeconds).
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.DefaultRequestHeaders.UserAgent.ParseAdd("eShopOnWeb-PublicApi");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // Never follow a redirect with billing credentials attached.
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = TimeSpan.FromSeconds(10)
            });

        return services;
    }
}

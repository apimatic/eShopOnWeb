using System;
using System.Net.Http;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionRegistration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration, bool sandboxOnly)
    {
        services.AddOptions<MaxioOptions>().Bind(configuration.GetSection("Maxio"))
            .PostConfigure(options =>
            {
                options.ApiKey ??= configuration["MAXIO_API_KEY"];
                options.Subdomain ??= configuration["MAXIO_SITE_SUBDOMAIN"];
                options.ProductFamilyHandle ??= configuration["MAXIO_DEFAULT_PRODUCT_FAMILY"];
            });

        // Share the concurrency budget and cooldown across requests. Rotate pooled connections for DNS changes.
        services.AddHttpClient("Maxio")
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<MaxioClient>(sp,
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("Maxio")));
        services.AddSingleton<ISubscriptionBilling>(sp => new MaxioBilling(
            sp.GetRequiredService<MaxioClient>(), sp.GetRequiredService<IOptions<MaxioOptions>>(), sandboxOnly));
    }
}

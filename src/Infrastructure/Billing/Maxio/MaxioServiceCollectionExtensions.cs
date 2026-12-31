using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // Missing settings do not stop the host: the rest of the API works without billing, and
        // the subscription endpoints report that it is unavailable.
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddMemoryCache();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
                if (options.TryGetBaseAddress(out var baseAddress))
                {
                    client.BaseAddress = baseAddress;
                }
                client.Timeout = TimeSpan.FromSeconds(30);
            })
            // The default request logging would write customer references (emails) to the log.
            .RemoveAllLoggers();

        return services;
    }
}

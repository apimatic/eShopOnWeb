using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio as the billing provider. Incomplete settings make billing requests fail rather than the
    /// host, because the rest of the shop does not depend on them.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.CONFIG_NAME));
        services.AddHttpClient<IBillingProvider, MaxioBillingProvider>(client => client.Timeout = TimeSpan.FromSeconds(30))
            .RedactLoggedHeaders(new[] { "Authorization" });

        return services;
    }
}

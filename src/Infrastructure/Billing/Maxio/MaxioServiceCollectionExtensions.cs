using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="ISubscriptionService"/> backed by Maxio. Missing settings do not stop the host from
    /// starting, because the rest of the shop works without billing; they fail the billing calls instead.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services)
    {
        services.AddOptions<MaxioOptions>().BindConfiguration(MaxioOptions.SectionName);
        services.AddMemoryCache();
        services.AddHttpClient<MaxioClient>(client => client.Timeout = TimeSpan.FromSeconds(20))
            // The default loggers write request URLs, which carry customer references, i.e. email addresses.
            .RemoveAllLoggers();
        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}

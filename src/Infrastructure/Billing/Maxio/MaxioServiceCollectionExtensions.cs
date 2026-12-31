using System.Net.Http;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // Validated on first use rather than at startup, so the rest of the shop runs without billing configured.
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();

        services.AddMemoryCache();
        services.AddSingleton<SubscriberLock>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        services.AddHttpClient<MaxioClient>(client => client.Timeout = Timeout.InfiniteTimeSpan) // MaxioClient times out per call
            .RedactLoggedHeaders(new[] { "Authorization" })
            // Maxio allows 4 concurrent calls per site; further calls from this instance queue for a connection.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { MaxConnectionsPerServer = 4 });

        return services;
    }
}

using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing. Settings are validated on first use rather than at startup, so that the rest of
    /// the application keeps working where billing is not configured.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SECTION_NAME));
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();

        services.AddMemoryCache();
        services.AddHttpClient(MaxioApiClient.HTTP_CLIENT_NAME, client => client.Timeout = Timeout.InfiniteTimeSpan) // set per call
            .RemoveAllLoggers(); // the default ones log query strings, which can contain e-mail addresses
        services.AddSingleton<MaxioApiClient>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        return services;
    }
}

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioDependencies
{
    /// <summary>
    /// Registers the Maxio (Chargify) Advanced Billing integration: options bound from
    /// the "Maxio:" configuration section, the Billing API client (typed
    /// <see cref="System.Net.Http.IHttpClientFactory"/> client), and the subscription
    /// orchestration service.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.ConfigurationSectionName));

        // Typed HttpClient registration for the Billing API adapter. AddHttpClient<T>
        // only registers the concrete type, so forward the interface onto it.
        services.AddHttpClient<MaxioBillingClient>();
        services.AddScoped<IMaxioBillingClient>(serviceProvider =>
            serviceProvider.GetRequiredService<MaxioBillingClient>());

        services.AddScoped<IMaxioSubscriptionService, MaxioSubscriptionService>();

        return services;
    }
}
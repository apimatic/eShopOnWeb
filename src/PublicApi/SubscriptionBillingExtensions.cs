using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi;

public static class SubscriptionBillingExtensions
{
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.CONFIG_NAME));
        services.AddSingleton(TimeProvider.System);
        services.AddTransient<MaxioResilienceHandler>();
        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>(client => client.Timeout = TimeSpan.FromSeconds(30))
            .AddHttpMessageHandler(provider => provider.GetRequiredService<MaxioResilienceHandler>())
            // The default HttpClient logs include query strings, which here contain user references.
            .RemoveAllLoggers();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}

using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class SubscriptionBillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing. Missing settings do not stop
    /// the host: only subscription operations fail, so the rest of the application keeps working.
    /// </summary>
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.SectionName));

        // The default HttpClient loggers record full URLs, which would include user references.
        services.AddHttpClient<ISubscriptionBillingGateway, MaxioBillingGateway>()
            .RemoveAllLoggers();

        services.AddSingleton<SubscriberLock>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}

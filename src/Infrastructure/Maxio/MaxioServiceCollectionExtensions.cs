using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);
        services.Configure<MaxioSettings>(options =>
        {
            options.ApiKey = section[nameof(MaxioSettings.ApiKey)];
            options.Subdomain = section[nameof(MaxioSettings.Subdomain)];
            options.ProductFamilyHandle = section[nameof(MaxioSettings.ProductFamilyHandle)];
            options.BaseUrl = section[nameof(MaxioSettings.BaseUrl)];
        });
        services.AddSingleton<IKeyedLock, KeyedLock>();
        services.AddHttpClient<IMaxioClient, MaxioClient>();
        services.AddScoped<IMaxioBillingService, MaxioBillingService>();
        return services;
    }
}

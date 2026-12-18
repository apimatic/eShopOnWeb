using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioBillingServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);
        services.Configure<MaxioSettings>(options =>
        {
            options.ApiKey = section["ApiKey"] ?? string.Empty;
            options.Subdomain = section["Subdomain"] ?? string.Empty;
            options.ProductFamilyHandle = section["ProductFamilyHandle"] ?? string.Empty;
            options.BaseUrl = section["BaseUrl"];
        });

        services.AddSingleton<IMaxioBillingClient, MaxioBillingClient>();
        services.AddScoped<IMaxioBillingService, MaxioBillingService>();
        return services;
    }
}

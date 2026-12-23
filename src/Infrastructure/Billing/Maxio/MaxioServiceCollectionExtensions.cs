using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio as the billing system. Missing settings do not stop the application from
    /// starting; only billing requests fail, so the rest of the store keeps working.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddHttpClient<MaxioClient>(client => client.Timeout = TimeSpan.FromSeconds(30))
            // The default request logging prints full URLs, whose query strings identify shoppers.
            .RemoveAllLoggers();
        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        return services;
    }
}

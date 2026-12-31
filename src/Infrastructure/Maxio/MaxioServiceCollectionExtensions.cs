using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddHttpClient<MaxioApiClient>(client => client.Timeout = TimeSpan.FromSeconds(20))
            // The default loggers record full request URIs, which here include shopper identifiers.
            .RemoveAllLoggers();
        services.AddTransient<IBillingGateway, MaxioBillingGateway>();

        return services;
    }
}

using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio Advanced Billing as the <see cref="IBillingGateway"/>. Missing settings are
    /// reported when billing is used, so the rest of the application runs without them.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddSingleton<MaxioRequestThrottle>();
        services.AddTransient<MaxioTransportHandler>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>(client => client.Timeout = TimeSpan.FromSeconds(30))
            // The default request logging would write customer references (email addresses) to the log.
            .RemoveAllLoggers()
            .AddHttpMessageHandler<MaxioTransportHandler>();

        return services;
    }
}

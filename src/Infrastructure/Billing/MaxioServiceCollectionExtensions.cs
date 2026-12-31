using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Adds subscription billing backed by Maxio. Missing settings do not stop the application;
    /// the billing operations report that billing is not configured.
    /// </summary>
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services)
    {
        services.AddSingleton(sp => MaxioOptions.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<MaxioThrottle>();
        services.AddSingleton<MaxioSiteCache>();
        services.AddSingleton<SubscriberLock>();
        services.AddTransient<MaxioHttpHandler>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((sp, client) =>
            {
                var options = sp.GetRequiredService<MaxioOptions>();
                client.Timeout = TimeSpan.FromSeconds(60);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                if (options.IsConfigured)
                {
                    client.BaseAddress = options.ResolveBaseAddress();
                    // Basic authentication: the API key is the user name, the password is a literal X.
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                        Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:X")));
                }
            })
            // The default handlers log full URIs, which contain user identifiers.
            .RemoveAllLoggers()
            .AddHttpMessageHandler<MaxioHttpHandler>();

        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}

using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio. Missing settings do not stop the host:
    /// the rest of the application keeps working and subscription calls report it as unavailable.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));

        services.AddSingleton<KeyedLock>();
        services.AddSingleton<MaxioSiteCache>();
        services.AddSingleton<MaxioConcurrencyLimiter>();
        services.AddTransient<MaxioTransportHandler>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;

                client.BaseAddress = options.ResolveBaseAddress();
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                if (!string.IsNullOrWhiteSpace(options.ApiKey))
                {
                    // HTTP Basic: the API key is the user name and "X" the password.
                    var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey.Trim()}:X"));
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
                }
            })
            .AddHttpMessageHandler<MaxioTransportHandler>()
            // The default request logging would write full URLs, including customer references.
            .RemoveAllLoggers();

        return services;
    }
}

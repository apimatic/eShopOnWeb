using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Registers Maxio as the <see cref="ISubscriptionBillingGateway"/>. Missing settings do not stop the
    /// application from starting; only the subscription features report themselves unavailable.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddSingleton<MaxioConcurrencyLimiter>();
        services.AddSingleton<MaxioSiteCache>();
        services.AddTransient<MaxioTrafficHandler>();

        services.AddHttpClient<ISubscriptionBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
                if (options.GetConfigurationErrors().Count > 0) return;

                client.BaseAddress = options.GetBaseAddress();
                client.Timeout = RequestTimeout;
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                // HTTP Basic: the API key is the user name and the password is "X".
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:X")));
            })
            .AddHttpMessageHandler<MaxioTrafficHandler>()
            // The default request logging would record query strings, which contain email addresses.
            .RemoveAllLoggers();

        return services;
    }
}

using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing with Maxio. Missing settings do not stop the host: the
    /// subscription endpoints report that billing is unavailable and the rest of the app works.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.CONFIG_NAME));

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var settings = provider.GetRequiredService<IOptions<MaxioSettings>>().Value;
                if (settings.GetMissingKeys().Count > 0)
                {
                    return; // the gateway reports this on first use
                }

                client.BaseAddress = settings.GetBaseAddress();
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                // HTTP Basic with the API key as user name and "x" as password.
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                    "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.ApiKey}:x")));
            })
            // The default request logging would write user identifiers from query strings.
            .RemoveAllLoggers();

        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}

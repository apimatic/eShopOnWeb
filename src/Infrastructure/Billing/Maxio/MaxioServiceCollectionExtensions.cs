using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.SectionName));

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<MaxioSiteCache>();
        services.AddSingleton<MaxioConcurrencyGate>();
        services.AddTransient<MaxioConcurrencyHandler>();
        services.AddTransient<MaxioReadRetryHandler>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var settings = provider.GetRequiredService<IOptions<MaxioSettings>>().Value;

                client.Timeout = TimeSpan.FromSeconds(30);
                client.BaseAddress = settings.ResolveBaseAddress();
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                {
                    var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.ApiKey.Trim()}:X"));
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
                }
            })
            // The default request logging includes query strings, which here carry shoppers' email addresses.
            .RemoveAllLoggers()
            .AddHttpMessageHandler<MaxioReadRetryHandler>()
            .AddHttpMessageHandler<MaxioConcurrencyHandler>();

        return services;
    }
}

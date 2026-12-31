using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio as the <see cref="IBillingGateway"/>. The settings are checked on first use rather
    /// than at startup, so that a shop without billing settings can still serve its catalog.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.CONFIG_NAME));
        services.AddMemoryCache();
        services.AddTransient<MaxioRetryHandler>();
        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var settings = provider.GetRequiredService<IOptions<MaxioSettings>>().Value;
                settings.Validate();

                client.BaseAddress = settings.GetApiBaseAddress();
                client.Timeout = TimeSpan.FromSeconds(30);
                // Maxio takes the API key as the user name and ignores the password.
                var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x"));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            })
            // The default loggers write full request URLs, which can contain shoppers' user names.
            .RemoveAllLoggers()
            .AddHttpMessageHandler<MaxioRetryHandler>();

        return services;
    }
}

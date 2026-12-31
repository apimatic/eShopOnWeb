using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioServiceCollectionExtensions
{
    // Maxio serves at most this many calls per site at a time and throttles sites that exceed it.
    private const int MAX_CONCURRENT_CALLS = 4;

    /// <summary>
    /// Adds subscription billing backed by Maxio Advanced Billing. Settings are validated on first use rather than at startup,
    /// so that the rest of the application still runs where billing is not configured.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services)
    {
        services.AddOptions<MaxioSettings>()
            .BindConfiguration(MaxioSettings.CONFIG_NAME)
            .ValidateDataAnnotations();

        services.AddMemoryCache();
        services.AddTransient<TransientReadRetryHandler>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var settings = provider.GetRequiredService<IOptions<MaxioSettings>>().Value;
                client.BaseAddress = settings.GetBaseAddress();
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:X")));
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                MaxConnectionsPerServer = MAX_CONCURRENT_CALLS,
                AllowAutoRedirect = false
            })
            .AddHttpMessageHandler<TransientReadRetryHandler>()
            // The default loggers write full request URIs, whose query strings contain email addresses.
            .RemoveAllLoggers();

        return services;
    }
}

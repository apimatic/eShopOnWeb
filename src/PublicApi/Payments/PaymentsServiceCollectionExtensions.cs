using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PaymentsServiceCollectionExtensions
{
    public static IServiceCollection AddPayments(this IServiceCollection services, IConfiguration configuration)
    {
        // Fails the host at startup when a credential/setting is missing or blank (names the key, never the value).
        var settings = PayPalSettings.Load(configuration);
        services.AddSingleton(settings);

        // The options object is built once, when the client is first resolved: a rotated secret needs a restart.
        services.AddPayPalServerSdkClient(options =>
            {
                options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId, ClientSecret = settings.ClientSecret };
                options.Timeout = TimeSpan.FromSeconds(20);   // per attempt; the gateway bounds the whole call
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl;   // verbatim, token request included
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<KeyedLock>();
        services.AddScoped<PayPalGateway>();
        services.AddScoped<PaymentService>();
        services.AddScoped<SavedCardService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}

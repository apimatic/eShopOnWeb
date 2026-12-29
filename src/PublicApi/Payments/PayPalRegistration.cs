using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalRegistration
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        // Throws at startup when a PayPal:* key is missing/blank: the host refuses to boot.
        var settings = PayPalSettings.Load(configuration);
        services.AddSingleton(settings);

        // The SDK client is a singleton built once (first resolve); rotating a secret needs a restart.
        services.AddPayPalServerSdkClient(options =>
        {
            options.Oauth2 = new OAuth2ClientCredentials
            {
                ClientId = settings.ClientId,
                ClientSecret = settings.ClientSecret
            };
            options.Environment = ServerEnvironment.Sandbox;
            if (settings.BaseUrl is not null)
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl;

            // Per attempt; the whole-call budget is enforced by the services with a CancellationToken.
            options.Timeout = TimeSpan.FromSeconds(30);

            // Request bodies carry card numbers: never log them.
            options.Logging = new PayPalServerSdk.Core.Configuration.LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<KeyedGate>();
        services.AddScoped<PayPalGateway>();
        services.AddScoped<PaymentService>();
        services.AddScoped<PaymentMethodService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}

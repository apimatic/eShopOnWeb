using System;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, PayPalSettings settings)
    {
        settings.Validate(); // refuse to start on missing/blank credentials, currency or an unusable environment

        services.AddSingleton(settings);

        // Built once, when the client is first resolved; a rotated secret needs a restart.
        services.AddPayPalServerSdkClient(options =>
        {
            options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!, ClientSecret = settings.ClientSecret! };
            options.Timeout = TimeSpan.FromSeconds(20); // per attempt; PayPalGateway bounds a whole call
            options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Used verbatim for every call, the token request included (it resolves through the same server).
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim();
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<PaymentLocks>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<ShopOrderService>();
        services.AddScoped<PaymentMethodService>();
        services.AddScoped<PaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}

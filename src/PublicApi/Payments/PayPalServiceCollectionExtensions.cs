using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        // Throws at startup (host refuses to boot) when configuration is missing/invalid.
        var settings = PayPalSettings.Load(configuration);
        services.AddSingleton(settings);

        services.AddPayPalServerSdkClient(options =>
            {
                options.Environment = ServerEnvironment.Sandbox;
                options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId, ClientSecret = settings.ClientSecret };
                // PayPal:BaseUrl, when set, is used verbatim for every call (the token request is built from the same server node).
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!;
                options.Timeout = TimeSpan.FromSeconds(30);   // per attempt; PayPalCaller bounds the whole call
                // Requests carry card data: body/header logging stays at its default (off); never enable it.
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<PayPalCaller>();
        services.AddSingleton<KeyedLock>();
        services.AddScoped<OrderPlacementService>();
        services.AddScoped<PaymentService>();
        services.AddScoped<SavedCardService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}

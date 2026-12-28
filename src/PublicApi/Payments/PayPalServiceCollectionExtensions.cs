using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Registers the PayPal SDK client and the payment services. Throws at startup when the PayPal
    /// settings are missing or invalid, so a misconfigured deployment never starts.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = PayPalOptions.Load(configuration);   // fail fast: ClientId, ClientSecret, Currency, Environment/BaseUrl
        services.AddSingleton(Options.Create(settings));

        services.AddPayPalServerSdkClient(options =>
        {
            options.Environment = ServerEnvironment.Sandbox;
            options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId, ClientSecret = settings.ClientSecret };
            // Per attempt; PayPalGateway bounds the whole call.
            options.Timeout = TimeSpan.FromSeconds(30);
            // An override is used verbatim for every call, token request included (the token URL resolves through the same server node).
            if (settings.BaseUrl is not null)
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl;
            // Request bodies carry card details: never let the SDK log them, and never let PAY_PAL_SERVER_SDK_LOG arm it.
            options.Logging = options.Logging with { LogRequestBody = false, LoggerFactory = NullLoggerFactory.Instance };
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<KeyedLocks>();
        services.AddScoped<IPayPalGateway, PayPalGateway>();
        services.AddScoped<PaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}

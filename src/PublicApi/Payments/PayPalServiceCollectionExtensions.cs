using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        // Throws at startup when anything is missing: the host refuses to boot rather than failing on the first payment.
        var settings = PayPalSettings.Load(configuration);
        services.AddSingleton(settings);

        services.AddPayPalServerSdkClient(options =>
        {
            options.Environment = ServerEnvironment.Sandbox;
            options.Oauth2 = new OAuth2ClientCredentials
            {
                ClientId = settings.ClientId,
                ClientSecret = settings.ClientSecret
            };
            // BaseUrl, when set, applies to every call including the OAuth token request (same server group).
            if (settings.BaseUrl is not null)
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl;

            options.Timeout = TimeSpan.FromSeconds(20); // per attempt
            options.Retry = new RetryOptions { MaxRetries = 2 }; // POST is never resent on 5xx/timeouts by default; the app converges writes itself
            // Card numbers travel in request bodies: never log them. LoggerFactory is filled from the container by the extension.
            options.Logging = new LoggingOptions
            {
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false
            };
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<KeyedLock>();
        services.AddScoped<PaymentMethodService>();
        services.AddScoped<OrderPlacementService>();
        services.AddScoped<PaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}

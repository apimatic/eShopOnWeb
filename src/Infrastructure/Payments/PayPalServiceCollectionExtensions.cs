using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public static class PayPalServiceCollectionExtensions
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        // Fail fast at startup if configuration is incomplete.
        var settings = PayPalSettings.Load(configuration);
        services.AddSingleton(settings);

        services.AddPayPalServerSdkClient(options =>
            {
                // Built once when the client is first resolved; rotating the secret needs a restart.
                options.Environment = ServerEnvironment.Sandbox;
                options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!, ClientSecret = settings.ClientSecret! };
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Same server group serves the OAuth token request, so this redirects every call.
                    options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!.TrimEnd('/');
                }
                options.Timeout = TimeSpan.FromSeconds(20); // per attempt
                options.Logging = new PayPalServerSdk.Core.Configuration.LoggingOptions { LogRequestBody = false }; // card data travels in request bodies
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<PayPalKeyedLock>();
        services.AddScoped<PaymentMethodService>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}

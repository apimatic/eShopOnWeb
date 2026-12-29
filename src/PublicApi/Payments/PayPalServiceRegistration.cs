using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceRegistration
{
    /// <summary>Binds and validates the PayPal section (throws at startup when invalid) and registers the SDK client once.</summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = PayPalSettings.LoadAndValidate(configuration);
        services.AddSingleton(settings);

        services.AddPayPalServerSdkClient(options =>
        {
            options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId, ClientSecret = settings.ClientSecret };
            // Per attempt; writes override this per call (retries off). Request bodies are never logged (LogRequestBody stays off).
            options.Timeout = TimeSpan.FromSeconds(15);
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // One server group serves the token request and every operation, so this reaches them all.
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<PaymentLocks>();
        services.AddScoped<PayPalGateway>();
        services.AddScoped<PaymentService>();
        return services;
    }
}

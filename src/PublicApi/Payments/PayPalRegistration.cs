using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalRegistration
{
    /// <summary>
    /// Binds <c>PayPal:</c>, refuses to start when it is unusable, and registers the SDK client and
    /// the payment services. Options are built once, when the client is first resolved; a rotated
    /// secret takes effect on restart.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        settings.Validate();

        services.AddSingleton(settings);
        services.TryAddSingleton(TimeProvider.System);

        services.AddPayPalServerSdkClient(options =>
            {
                options.Environment = ServerEnvironment.Sandbox;
                options.Oauth2 = new OAuth2ClientCredentials
                {
                    ClientId = settings.ClientId.Trim(),
                    ClientSecret = settings.ClientSecret.Trim()
                };
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Applies to every operation and to the OAuth token request (same server group).
                    options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim();
                }
                options.Timeout = TimeSpan.FromSeconds(20); // per attempt
                // Logging defaults stay: request bodies (card data) and headers are NOT logged; the container's
                // logger factory is used, which also disarms the SDK's PAY_PAL_SERVER_SDK_LOG switch.
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<IPayPalGateway, PayPalGateway>();
        services.AddScoped<PaymentService>();
        return services;
    }
}

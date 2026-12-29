using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PaymentsServiceCollectionExtensions
{
    /// <summary>
    /// Binds <c>PayPal:*</c>, refuses to start on a bad configuration, and registers one long-lived SDK client.
    /// The options are captured when the client is first resolved: rotating a secret needs a restart.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        settings.Validate();   // fail fast, before the host serves anything
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(settings));

        services.AddPayPalServerSdkClient(options =>
            {
                options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!, ClientSecret = settings.ClientSecret! };
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!;   // also used for the token request
                options.Timeout = TimeSpan.FromSeconds(30);                      // per attempt
                options.Logging = new PayPalServerSdk.Core.Configuration.LoggingOptions { LogRequestBody = false }; // bodies carry card numbers
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<PaymentTurns>();
        services.AddScoped<PayPalGateway>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<SavedCardService>();
        return services;
    }
}

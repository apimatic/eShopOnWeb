using System;
using System.Net.Http;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Registers PayPal payments. Settings are validated right here, while the host is being built,
    /// so a missing credential stops startup instead of surfacing on the first payment.
    /// The SDK options are built once when the singleton client is first resolved: a rotated secret needs a restart.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalOptions.SectionName).Get<PayPalOptions>() ?? new PayPalOptions();
        settings.Validate();
        services.AddSingleton(settings);

        services.AddPayPalServerSdkClient(options =>
        {
            options.Oauth2 = new OAuth2ClientCredentials
            {
                ClientId = settings.ClientId!.Trim(),
                ClientSecret = settings.ClientSecret!.Trim()
            };
            options.Environment = ServerEnvironment.Sandbox;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Same server group serves the OAuth token request and every operation.
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim().TrimEnd('/');
            }
            options.Timeout = TimeSpan.FromSeconds(30); // per attempt; the total budget is owned by PaymentService
            // Card numbers / CVV travel in request bodies: never let the SDK log them.
            options.Logging = new LoggingOptions
            {
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false
            };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<KeyedLocks>();
        services.AddScoped<IPayPalGateway, PayPalGateway>();
        services.AddScoped<IPaymentService, PaymentService>();
        return services;
    }
}

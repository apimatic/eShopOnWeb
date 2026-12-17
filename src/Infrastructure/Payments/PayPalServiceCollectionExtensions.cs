using System;
using System.Net.Http;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public static class PayPalServiceCollectionExtensions
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PayPalSettings>()
            .Bind(configuration.GetSection("PayPal"))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ClientId), "PayPal:ClientId is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ClientSecret), "PayPal:ClientSecret is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Environment), "PayPal:Environment is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Currency), "PayPal:Currency is not configured.")
            .Validate(
                s => string.Equals(s.Environment, "sandbox", StringComparison.OrdinalIgnoreCase),
                "PayPal:Environment must be 'sandbox' for this SDK build.")
            .ValidateOnStart();

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<PayPalSettings>>().Value;
            var loggerFactory = sp.GetRequiredService<ILoggerFactory>();

            var httpClient = new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            {
                Timeout = Timeout.InfiniteTimeSpan
            };

            var options = new PayPalServerSdkClientOptions
            {
                Environment = ServerEnvironment.Sandbox,
                Oauth2 = new OAuth2ClientCredentials
                {
                    ClientId = settings.ClientId,
                    ClientSecret = settings.ClientSecret
                },
                Timeout = TimeSpan.FromSeconds(15),
                Retry = new RetryOptions
                {
                    MaxRetries = 2,
                    Delay = TimeSpan.FromMilliseconds(500)
                },
                Logging = new LoggingOptions
                {
                    LoggerFactory = loggerFactory,
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    RedactedKeys =
                    [
                        "sig", "signature", "access_token", "apikey", "api_key", "client_secret",
                        "password", "refresh_token", "code", "assertion", "client_assertion",
                        "number", "card_number", "security_code", "cvv", "cvc", "pan", "expiry"
                    ]
                }
            };

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!;
            }

            return new PayPalServerSdkClient(httpClient, options);
        });

        services.AddScoped<IPaymentGateway, PayPalPaymentGateway>();
        services.AddScoped<IOrderPaymentService, OrderPaymentService>();
        services.AddScoped<IPaymentMethodService, PaymentMethodService>();
        return services;
    }
}

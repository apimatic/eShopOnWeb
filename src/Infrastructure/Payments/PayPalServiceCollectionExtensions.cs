using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Servers;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public static class PayPalServiceCollectionExtensions
{
    public const string PayPalSectionName = "PayPal";

    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(PayPalSectionName);
        var options = new PayPalOptions
        {
            ClientId = FirstNonBlank(section["ClientId"], Environment.GetEnvironmentVariable("PAYPAL_CLIENT_ID")),
            ClientSecret = FirstNonBlank(section["ClientSecret"], Environment.GetEnvironmentVariable("PAYPAL_CLIENT_SECRET")),
            Environment = FirstNonBlank(section["Environment"], Environment.GetEnvironmentVariable("PAYPAL_ENVIRONMENT")),
            Currency = FirstNonBlank(section["Currency"], Environment.GetEnvironmentVariable("PAYPAL_CURRENCY")),
            BaseUrl = FirstNonBlankOrNull(section["BaseUrl"], Environment.GetEnvironmentVariable("PAYPAL_BASE_URL"))
        };

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(options.ClientId)) missing.Add("PayPal:ClientId");
        if (string.IsNullOrWhiteSpace(options.ClientSecret)) missing.Add("PayPal:ClientSecret");
        if (string.IsNullOrWhiteSpace(options.Environment)) missing.Add("PayPal:Environment");
        if (string.IsNullOrWhiteSpace(options.Currency)) missing.Add("PayPal:Currency");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"PayPal configuration is incomplete. Configure: {string.Join(", ", missing)}.");
        }

        if (!string.Equals(options.Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "PayPal:Environment must be 'sandbox'. The PayPal Server SDK declares only the sandbox environment.");
        }

        options.Currency = options.Currency.Trim().ToUpperInvariant();
        options.ClientId = options.ClientId.Trim();
        options.ClientSecret = options.ClientSecret.Trim();
        options.Environment = "sandbox";
        options.BaseUrl = string.IsNullOrWhiteSpace(options.BaseUrl) ? null : options.BaseUrl;

        services.AddSingleton(options);
        services.AddSingleton(sp =>
        {
            var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
            var defaultRedacted = new LoggingOptions().RedactedKeys;
            var redacted = new List<string>(defaultRedacted)
            {
                "card", "number", "card_number", "pan", "cvv", "cvc", "security_code", "expiry", "vault_id"
            };

            var sdkOptions = new PayPalServerSdkClientOptions
            {
                Environment = ServerEnvironment.Sandbox,
                Oauth2 = new OAuth2ClientCredentials
                {
                    ClientId = options.ClientId,
                    ClientSecret = options.ClientSecret
                },
                Timeout = TimeSpan.FromSeconds(20),
                Retry = new RetryOptions
                {
                    MaxRetries = 2,
                    Delay = TimeSpan.FromMilliseconds(250),
                    BackoffFactor = 2
                },
                Logging = new LoggingOptions
                {
                    LoggerFactory = loggerFactory,
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    RedactedKeys = redacted
                }
            };

            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                sdkOptions.Server.Default.Sandbox.BaseUrl = options.BaseUrl;
            }

            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            };
            var httpClient = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            return new PayPalServerSdkClient(httpClient, sdkOptions);
        });

        services.AddScoped<IPaymentGateway, PayPalGateway>();
        services.AddScoped<IPaymentService, PaymentService>();
        return services;
    }

    private static string FirstNonBlank(string? primary, string? fallback)
        => !string.IsNullOrWhiteSpace(primary) ? primary : (fallback ?? string.Empty);

    private static string? FirstNonBlankOrNull(string? primary, string? fallback)
        => !string.IsNullOrWhiteSpace(primary) ? primary : (!string.IsNullOrWhiteSpace(fallback) ? fallback : null);
}

using PayPalServerSdk;
using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Registers the PayPal SDK client (singleton, built once on first resolve) and the payment services.
    /// The host refuses to start when the PayPal configuration is invalid.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PayPalOptions>()
            .Bind(configuration.GetSection(PayPalOptions.SectionName))
            .Validate(o => o.Validate().Count == 0, "Invalid PayPal configuration.")
            .ValidateOnStart();

        // Explicit, key-named startup check so the operator sees which keys are wrong (never the values).
        var bound = configuration.GetSection(PayPalOptions.SectionName).Get<PayPalOptions>() ?? new PayPalOptions();
        var problems = bound.Validate();
        if (problems.Count > 0)
            throw new InvalidOperationException("PayPal configuration is invalid: " + string.Join(" ", problems));

        services.AddPayPalServerSdkClient(options =>
            {
                options.Oauth2 = new OAuth2ClientCredentials
                {
                    ClientId = bound.ClientId!.Trim(),
                    ClientSecret = bound.ClientSecret!.Trim(),
                };
                // Per-attempt bound; the whole-call budget is enforced by PayPalGateway.
                options.Timeout = TimeSpan.FromSeconds(15);
                // Only reads / DELETE are resent by the SDK; POSTs are settled by the app (same PayPal-Request-Id).
                options.Retry = new RetryOptions { MaxRetries = 2 };
                // Card numbers travel in JSON request bodies, which the SDK logs verbatim when body logging is on.
                // Keep it off and assign a factory explicitly so PAY_PAL_SERVER_SDK_LOG=trace cannot force it on.
                options.Logging = new LoggingOptions
                {
                    LoggerFactory = NullLoggerFactory.Instance,
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                };
                if (!string.IsNullOrWhiteSpace(bound.BaseUrl))
                {
                    // Verbatim for every call, including the OAuth token request.
                    options.Server.Default.Sandbox.BaseUrl = bound.BaseUrl.Trim();
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<PayPalGateway>();
        services.AddSingleton<KeyedLocks>();
        services.AddScoped<PaymentMethodService>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}

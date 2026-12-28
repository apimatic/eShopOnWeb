using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section.</summary>
public sealed class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional override; used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }
}

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Binds and validates the PayPal settings (the host refuses to start when they are unusable), registers the SDK client
    /// and the payment services.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new PayPalSettings();
        configuration.GetSection(PayPalSettings.SectionName).Bind(settings);
        // Same account, different delivery: fall back to the plain environment variables when the section is blank.
        settings.ClientId = Pick(settings.ClientId, configuration["PAYPAL_CLIENT_ID"]);
        settings.ClientSecret = Pick(settings.ClientSecret, configuration["PAYPAL_CLIENT_SECRET"]);
        settings.Environment = Pick(settings.Environment, configuration["PAYPAL_ENVIRONMENT"]);
        settings.Currency = Pick(settings.Currency, configuration["PAYPAL_CURRENCY"]);
        Validate(settings);
        settings.Currency = settings.Currency!.Trim().ToUpperInvariant();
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
                // One server group serves the token request and every operation, so this redirects all of them.
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim();
            }
            options.Timeout = TimeSpan.FromSeconds(20); // per attempt; callers also bound the whole call
            options.Retry = new RetryOptions { MaxRetries = 2 };
            // Card data travels in request bodies: never log them, and pin the logger so PAY_PAL_SERVER_SDK_LOG
            // cannot switch body logging on.
            options.Logging = new LoggingOptions
            {
                LoggerFactory = NullLoggerFactory.Instance,
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false
            };
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<KeyedLocks>();
        services.AddScoped<CheckoutService>();
        services.AddScoped<PaymentMethodService>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }

    private static string? Pick(string? primary, string? fallback) =>
        string.IsNullOrWhiteSpace(primary) ? fallback : primary;

    private static void Validate(PayPalSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured. Set it via user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(s.ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured. Set it via user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(s.Currency) || s.Currency.Trim().Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a three-letter ISO-4217 code.");
        var hasBaseUrl = !string.IsNullOrWhiteSpace(s.BaseUrl);
        if (hasBaseUrl && !(Uri.TryCreate(s.BaseUrl!.Trim(), UriKind.Absolute, out var uri)
                            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException("PayPal:BaseUrl must be an absolute http(s) URL when set.");
        if (!hasBaseUrl && !string.IsNullOrWhiteSpace(s.Environment)
            && !string.Equals(s.Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "PayPal:Environment must be 'sandbox' (the only environment the PayPal SDK declares) unless PayPal:BaseUrl is set.");
    }
}

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>Bound from the "PayPal:" configuration section. No value is hard-coded anywhere.</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional. When set it is the API base address used verbatim for every PayPal call (token request included).</summary>
    public string? BaseUrl { get; set; }

    // Currencies with two decimal places; amounts are sent with exactly two decimals.
    private static readonly HashSet<string> TwoDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "USD", "EUR", "GBP", "CAD", "AUD", "CHF", "SEK", "NOK", "DKK", "PLN", "NZD", "SGD", "MXN", "BRL"
    };

    public void Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) missing.Add("PayPal:ClientId");
        if (string.IsNullOrWhiteSpace(ClientSecret)) missing.Add("PayPal:ClientSecret");
        if (string.IsNullOrWhiteSpace(Environment)) missing.Add("PayPal:Environment");
        if (string.IsNullOrWhiteSpace(Currency)) missing.Add("PayPal:Currency");
        if (missing.Count > 0)
            throw new InvalidOperationException("PayPal is not configured: missing or blank " + string.Join(", ", missing) +
                ". Set them via user-secrets or environment configuration before starting the app.");

        if (!string.Equals(Environment!.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PayPal:Environment must be 'sandbox'; the PayPal SDK declares no other environment.");
        if (!TwoDecimalCurrencies.Contains(Currency!.Trim()))
            throw new InvalidOperationException("PayPal:Currency must be one of: " + string.Join(", ", TwoDecimalCurrencies));
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("PayPal:BaseUrl must be an absolute URI when set.");
    }

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();
}

public static class PayPalServiceCollectionExtensions
{
    /// <summary>Binds and validates PayPal settings (host refuses to start when invalid) and registers the SDK client and services.</summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalOptions.SectionName).Get<PayPalOptions>() ?? new PayPalOptions();
        settings.Validate();
        services.AddSingleton(settings);

        // The options object is built once, when the client is first resolved; rotating the secret needs a restart.
        services.AddPayPalServerSdkClient(options =>
        {
            options.Environment = ServerEnvironment.Sandbox;
            options.Oauth2 = new OAuth2ClientCredentials
            {
                ClientId = settings.ClientId!.Trim(),
                ClientSecret = settings.ClientSecret!.Trim(),
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!.Trim();
            }
            options.Timeout = TimeSpan.FromSeconds(30); // per attempt; whole calls are bounded by the gateway budget
            // Card numbers and CVV travel in request bodies: never log bodies or headers.
            options.Logging = new LoggingOptions
            {
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
            };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<KeyedLock>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<SavedCardService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}

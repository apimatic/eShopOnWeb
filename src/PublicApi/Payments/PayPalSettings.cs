using System;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal:" configuration section (user-secrets / environment). Nothing here has a hard-coded value.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>Fails fast (host refuses to start) when a required value is missing or blank. Never echoes values.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured. Set it via user-secrets or the PAYPAL_CLIENT_ID environment variable mapping.");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured. Set it via user-secrets or the PAYPAL_CLIENT_SECRET environment variable mapping.");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter ISO currency code.");
        if (Currency.Trim().ToUpperInvariant() is "JPY" or "HUF" or "TWD" or "KRW")
            throw new InvalidOperationException("PayPal:Currency: zero/odd-decimal currencies are not supported (amounts are formatted with 2 decimals).");
        if (string.IsNullOrWhiteSpace(Environment) ||
            !string.Equals(Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PayPal:Environment must be 'sandbox' (the only environment this SDK declares).");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("PayPal:BaseUrl must be an absolute URL when set.");
    }

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();
    public static string Fmt(decimal v) => v.ToString("F2", CultureInfo.InvariantCulture);
    public static decimal Parse(string? v) => decimal.Parse(v ?? "0", CultureInfo.InvariantCulture);
}

public static class PayPalRegistration
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        settings.Validate();
        services.AddSingleton(settings);
        services.AddSingleton<KeyedTurns>();

        services.AddPayPalServerSdkClient(options =>
        {
            options.Environment = ServerEnvironment.Sandbox;
            options.Oauth2 = new OAuth2ClientCredentials
            {
                ClientId = settings.ClientId!.Trim(),
                ClientSecret = settings.ClientSecret!.Trim(),
            };
            // BaseUrl, when set, is used verbatim for every call (the token request is built from the same server).
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim();
            options.Timeout = TimeSpan.FromSeconds(20);          // per attempt
            options.Retry = new PayPalServerSdk.Core.Configuration.RetryOptions { MaxRetries = 2 };
            options.Logging = new PayPalServerSdk.Core.Configuration.LoggingOptions { LogRequestBody = false };  // request bodies carry card data
        });

        services.AddScoped<SavedCardService>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}

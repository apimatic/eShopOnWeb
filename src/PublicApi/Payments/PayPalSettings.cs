using System;
using System.Linq;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section. No value is hard-coded here.</summary>
public sealed class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional override used as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Binds the section; a blank key falls back to its PAYPAL_* environment variable.</summary>
    public static PayPalSettings Load(IConfiguration configuration)
    {
        var s = configuration.GetSection(SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        s.ClientId = Pick(s.ClientId, "PAYPAL_CLIENT_ID");
        s.ClientSecret = Pick(s.ClientSecret, "PAYPAL_CLIENT_SECRET");
        s.Environment = Pick(s.Environment, "PAYPAL_ENVIRONMENT");
        s.Currency = Pick(s.Currency, "PAYPAL_CURRENCY");
        return s;
    }

    private static string Pick(string? configured, string envVar)
        => !string.IsNullOrWhiteSpace(configured) ? configured.Trim() : (System.Environment.GetEnvironmentVariable(envVar) ?? string.Empty).Trim();

    /// <summary>Fail fast at startup: names the missing key, never echoes a value.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured (user-secrets or PAYPAL_CLIENT_ID).");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured (user-secrets or PAYPAL_CLIENT_SECRET).");
        if (!string.Equals(Environment, "sandbox", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PayPal:Environment must be 'sandbox' (the SDK declares no other environment; use PayPal:BaseUrl for any other host).");
        if (Currency.Length != 3 || !Currency.All(char.IsLetter))
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter ISO currency code.");
        Currency = Currency.ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)))
            throw new InvalidOperationException("PayPal:BaseUrl must be an absolute http(s) URL when set.");
    }
}

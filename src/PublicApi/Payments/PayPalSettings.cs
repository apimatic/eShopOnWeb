using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal" configuration section. No value is hard-coded.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional override. When set it is the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    public static PayPalSettings Load(IConfiguration configuration)
    {
        var s = new PayPalSettings();
        configuration.GetSection(SectionName).Bind(s);

        // Convenience: the same settings supplied as plain PAYPAL_* variables (names only; no values live in the repo).
        s.ClientId = Pick(s.ClientId, configuration["PAYPAL_CLIENT_ID"]);
        s.ClientSecret = Pick(s.ClientSecret, configuration["PAYPAL_CLIENT_SECRET"]);
        s.Environment = Pick(s.Environment, configuration["PAYPAL_ENVIRONMENT"]);
        s.Currency = Pick(s.Currency, configuration["PAYPAL_CURRENCY"]);
        s.BaseUrl = string.IsNullOrWhiteSpace(s.BaseUrl) ? null : s.BaseUrl.Trim();

        s.Validate();
        return s;
    }

    private static string Pick(string current, string? fallback) =>
        string.IsNullOrWhiteSpace(current) ? (fallback ?? string.Empty).Trim() : current.Trim();

    /// <summary>Refuses to start the host on missing configuration. Never echoes a value.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured (set it via user-secrets or environment).");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured (set it via user-secrets or environment).");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("PayPal:Environment is not configured.");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Length != 3)
            throw new InvalidOperationException("PayPal:Currency is not configured as a 3-letter ISO currency code.");
        Currency = Currency.ToUpperInvariant();
        if (BaseUrl is not null && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("PayPal:BaseUrl is not a valid absolute URL.");
        if (!Environment.Equals("sandbox", StringComparison.OrdinalIgnoreCase) && BaseUrl is null)
            throw new InvalidOperationException(
                "PayPal:Environment is not 'sandbox' and the SDK declares no other server; set PayPal:BaseUrl to the API base address.");
    }
}

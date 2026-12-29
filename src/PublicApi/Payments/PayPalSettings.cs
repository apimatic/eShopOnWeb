using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal:" configuration section. No value is hard-coded anywhere.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }

    /// <summary>Optional. When set it is the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Refuses to start the host on a missing/blank setting. Never echoes a value.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured (set it via user-secrets or the PAYPAL_CLIENT_ID environment variable).");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured (set it via user-secrets or the PAYPAL_CLIENT_SECRET environment variable).");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter currency code.");
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            // The SDK only declares a sandbox server; any other environment must say where PayPal is via PayPal:BaseUrl.
            if (!string.Equals(Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("PayPal:Environment must be 'sandbox' unless PayPal:BaseUrl is set.");
        }
        else if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("PayPal:BaseUrl is not an absolute URL.");
        }
    }

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();
}

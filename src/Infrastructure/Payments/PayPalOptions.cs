using System;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>Bound from the "PayPal:" configuration section. No value is defaulted or hard-coded.</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional. When set, used verbatim as the API base address for every PayPal call (including the token request).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (naming the configuration KEY, never a value) when the settings are unusable, so the host refuses to start.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured (set it via user-secrets or the PAYPAL_CLIENT_ID environment variable).");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured (set it via user-secrets or the PAYPAL_CLIENT_SECRET environment variable).");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("PayPal:Environment is not configured (set it via user-secrets or the PAYPAL_ENVIRONMENT environment variable).");
        if (!string.Equals(Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PayPal:Environment must be 'sandbox'; the PayPal SDK in use declares no other environment.");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter ISO currency code (set it via user-secrets or the PAYPAL_CURRENCY environment variable).");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException("PayPal:BaseUrl must be an absolute http(s) URL when set.");
    }

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();
}

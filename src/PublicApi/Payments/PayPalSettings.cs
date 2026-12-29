using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional override, used verbatim as the API base address for every PayPal call.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (naming the config key, never the value) when the settings cannot run.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter ISO currency code.");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException("PayPal:BaseUrl must be an absolute http(s) URL.");
        if (!string.Equals(Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException(
                "PayPal:Environment must be 'sandbox' (the only environment the SDK declares) unless PayPal:BaseUrl is set.");
    }
}

using System;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = "sandbox";
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional. When set it is used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (naming the key, never the value) when the settings cannot be used.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter currency code.");
        if (string.IsNullOrWhiteSpace(BaseUrl)
            && !string.Equals(Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "PayPal:Environment must be 'sandbox' (the only environment the PayPal SDK declares) unless PayPal:BaseUrl is set.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("PayPal:BaseUrl is not an absolute URL.");
    }
}

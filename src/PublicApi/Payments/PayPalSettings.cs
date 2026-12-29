using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal:" configuration section. No values are hard-coded.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional override used verbatim as API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Fails fast (host refuses to start) on missing configuration. Names keys, never values.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured (set it via user-secrets or your secret store).");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured (set it via user-secrets or your secret store).");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter ISO currency code.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("PayPal:Environment is not configured.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("PayPal:BaseUrl is not an absolute URL.");
        if (string.IsNullOrWhiteSpace(BaseUrl) && !string.Equals(Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "PayPal:Environment is not 'Sandbox' and the SDK declares no other environment; set PayPal:BaseUrl to the API base address.");
    }
}

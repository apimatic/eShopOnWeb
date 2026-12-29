using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section (user-secrets / environment, never the repo).</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional. When set it is the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Whole-call budget for one handler's PayPal work.</summary>
    public TimeSpan CallBudget { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>Throws (at startup) naming the missing key - never echoing a value.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured. Set it with user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured. Set it with user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter currency code.");
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!string.Equals(Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "PayPal:Environment must be 'sandbox' (the only environment the SDK declares) unless PayPal:BaseUrl is set.");
        }
        else if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("PayPal:BaseUrl must be an absolute URL.");
        }
    }

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();
}

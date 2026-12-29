using System;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>Bound from the "PayPal" configuration section. No values are hard-coded anywhere.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;

    /// <summary>Optional override; used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout for one PayPal HTTP call.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Total budget for one logical PayPal operation (all retries and token requests included).</summary>
    public TimeSpan CallBudget { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>Total budget for the (many-call) reconciliation report.</summary>
    public TimeSpan ReportBudget { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>Throws (with the configuration KEY names only, never values) when settings are unusable.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("PayPal:Environment is not configured.");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            throw new InvalidOperationException("PayPal:Currency is not configured or is not a 3-letter currency code.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("PayPal:BaseUrl, when set, must be an absolute URL.");
        if (!string.Equals(Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException(
                "PayPal:Environment must be 'sandbox' (the only environment the SDK declares); to target another host set PayPal:BaseUrl explicitly.");
    }
}

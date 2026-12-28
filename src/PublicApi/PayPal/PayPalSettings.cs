using System;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>Bound from the <c>PayPal:</c> configuration section. No value is hard-coded anywhere.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    /// <summary>"Sandbox" is the only environment the SDK declares; anything else requires <see cref="BaseUrl"/>.</summary>
    public string Environment { get; set; } = "Sandbox";
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional. When set it is used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the list of problems (names of keys only, never values).</summary>
    public static string[] Validate(PayPalSettings s)
    {
        var errors = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(s.ClientId)) errors.Add("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(s.ClientSecret)) errors.Add("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(s.Currency) || s.Currency.Trim().Length != 3)
            errors.Add("PayPal:Currency must be a 3-letter ISO currency code.");
        else if (s.Currency.Trim().ToUpperInvariant() is "JPY" or "HUF" or "TWD" or "KRW" or "CLP" or "ISK" or "VND" or "BHD" or "KWD" or "OMR" or "JOD" or "TND")
            errors.Add("PayPal:Currency must be a 2-decimal currency; others are not supported by this integration.");
        if (string.IsNullOrWhiteSpace(s.BaseUrl))
        {
            if (!string.Equals(s.Environment?.Trim(), "Sandbox", StringComparison.OrdinalIgnoreCase))
                errors.Add("PayPal:Environment must be 'Sandbox' unless PayPal:BaseUrl is set (the SDK declares no other environment).");
        }
        else if (!Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
        {
            errors.Add("PayPal:BaseUrl must be an absolute http(s) URL.");
        }
        return errors.ToArray();
    }
}

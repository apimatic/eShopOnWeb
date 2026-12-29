using System;
using System.Collections.Generic;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal" configuration section. No value is defaulted or hard-coded here.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional override. When set it is used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) errors.Add("PayPal:ClientId is not configured (set it via user-secrets or environment).");
        if (string.IsNullOrWhiteSpace(ClientSecret)) errors.Add("PayPal:ClientSecret is not configured (set it via user-secrets or environment).");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            errors.Add("PayPal:Currency must be a 3-letter currency code.");
        else
        {
            if (IsNonTwoDecimal(Currency.Trim().ToUpperInvariant()))
                errors.Add("PayPal:Currency must be a two-decimal currency.");
        }
        if (!string.IsNullOrWhiteSpace(Environment) &&
            !string.Equals(Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(BaseUrl))
            errors.Add($"PayPal:Environment '{Environment}' is not supported by the SDK (sandbox only); set PayPal:BaseUrl to target another host.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)))
            errors.Add("PayPal:BaseUrl must be an absolute http(s) URL.");
        return errors;
    }

    private static bool IsNonTwoDecimal(string c) => c is "JPY" or "HUF" or "TWD" or "KRW" or "CLP" or "BHD" or "KWD" or "JOD" or "OMR" or "TND";

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();
}

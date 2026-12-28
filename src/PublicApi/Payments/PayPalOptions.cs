using System;
using System.Collections.Generic;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section.</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional override, used verbatim as the API base address for every PayPal call (token request included).</summary>
    public string? BaseUrl { get; set; }

    private static readonly HashSet<string> ZeroDecimal = new(StringComparer.OrdinalIgnoreCase) { "JPY", "HUF", "TWD" };

    public int CurrencyDecimals => ZeroDecimal.Contains(Currency ?? "") ? 0 : 2;

    /// <summary>Returns the list of problems (names of config keys only - never values).</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) problems.Add("PayPal:ClientId is not configured");
        if (string.IsNullOrWhiteSpace(ClientSecret)) problems.Add("PayPal:ClientSecret is not configured");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3) problems.Add("PayPal:Currency must be a 3-letter currency code");
        else if (Currency.Trim().ToUpperInvariant() is "BHD" or "KWD" or "OMR" or "JOD" or "TND") problems.Add("PayPal:Currency uses 3 decimals, which is not supported");
        if (string.IsNullOrWhiteSpace(Environment)) problems.Add("PayPal:Environment is not configured");
        else if (!string.Equals(Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            problems.Add("PayPal:Environment must be 'sandbox' (the only environment the SDK declares); use PayPal:BaseUrl to target another host");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            problems.Add("PayPal:BaseUrl must be an absolute http(s) URL when set");
        return problems;
    }

    /// <summary>Formats an amount as PayPal expects (string, invariant culture, currency decimals).</summary>
    public string FormatAmount(decimal amount) => amount.ToString("F" + CurrencyDecimals, CultureInfo.InvariantCulture);

    public bool IsRepresentable(decimal amount) => decimal.Round(amount, CurrencyDecimals) == amount;
}

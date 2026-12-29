using System;
using System.Collections.Generic;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>Bound from the "PayPal:" configuration section.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional. When set it is used verbatim as the base address of every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the list of configuration problems (key names only, never values).</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) problems.Add("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(ClientSecret)) problems.Add("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            problems.Add("PayPal:Currency is not configured (expected a 3-letter ISO code).");
        if (string.IsNullOrWhiteSpace(Environment))
            problems.Add("PayPal:Environment is not configured.");
        else if (!string.Equals(Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            problems.Add("PayPal:Environment must be 'sandbox': the bundled PayPal SDK only declares the sandbox environment.");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http")))
            problems.Add("PayPal:BaseUrl must be an absolute http(s) URL when set.");
        return problems;
    }

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();

    private static readonly HashSet<string> ZeroDecimal = new() { "JPY", "KRW", "HUF", "TWD", "CLP", "VND" };

    public int MinorUnits => ZeroDecimal.Contains(CurrencyCode) ? 0 : 2;

    /// <summary>Formats an amount for PayPal's string money fields, to the currency's minor unit.</summary>
    public string Format(decimal amount) =>
        Round(amount).ToString("F" + MinorUnits, CultureInfo.InvariantCulture);

    public decimal Round(decimal amount) => Math.Round(amount, MinorUnits, MidpointRounding.AwayFromZero);
}

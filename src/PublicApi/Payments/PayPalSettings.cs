using System.Linq;
using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional. When set it is the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    // Currencies whose minor unit is not 1/100 — the cent arithmetic here does not support them.
    private static readonly HashSet<string> NonCentCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "JPY", "HUF", "TWD", "KRW", "CLP", "VND", "ISK", "BHD", "KWD", "OMR", "JOD", "TND", "LYD"
    };

    public static PayPalSettings LoadAndValidate(IConfiguration configuration)
    {
        var s = configuration.GetSection(SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(s.ClientId)) problems.Add("PayPal:ClientId is not configured");
        if (string.IsNullOrWhiteSpace(s.ClientSecret)) problems.Add("PayPal:ClientSecret is not configured");
        if (string.IsNullOrWhiteSpace(s.Currency) || s.Currency.Trim().Length != 3
            || !s.Currency.Trim().All(char.IsLetter) || NonCentCurrencies.Contains(s.Currency.Trim()))
            problems.Add("PayPal:Currency must be a 3-letter code of a two-decimal currency");
        if (!string.IsNullOrWhiteSpace(s.BaseUrl))
        {
            if (!Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
                problems.Add("PayPal:BaseUrl must be an absolute http(s) URL when set");
        }
        else if (!string.Equals(s.Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add("PayPal:Environment must be 'sandbox' (the only environment the SDK declares) unless PayPal:BaseUrl is set");
        }
        if (problems.Count > 0)
            throw new InvalidOperationException("Invalid PayPal configuration: " + string.Join("; ", problems) + ".");
        s.Currency = s.Currency.Trim().ToUpperInvariant();
        return s;
    }
}

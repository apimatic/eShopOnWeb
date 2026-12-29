using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>Bound from the "PayPal" configuration section. No value is hard-coded anywhere.</summary>
public sealed class PayPalOptions
{
    public const string SectionName = "PayPal";

    // Currencies PayPal handles without minor units; this integration formats amounts with 2 decimals only.
    private static readonly HashSet<string> NoDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase) { "JPY", "HUF", "TWD" };

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the configuration KEYS that are missing or invalid (never their values).</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) problems.Add($"{SectionName}:ClientId is not configured");
        if (string.IsNullOrWhiteSpace(ClientSecret)) problems.Add($"{SectionName}:ClientSecret is not configured");
        if (string.IsNullOrWhiteSpace(Environment))
            problems.Add($"{SectionName}:Environment is not configured");
        else if (!string.Equals(Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            problems.Add($"{SectionName}:Environment must be 'sandbox' (the only environment the SDK declares)");
        if (string.IsNullOrWhiteSpace(Currency))
            problems.Add($"{SectionName}:Currency is not configured");
        else if (Currency.Trim().Length != 3 || NoDecimalCurrencies.Contains(Currency.Trim()))
            problems.Add($"{SectionName}:Currency must be a 3-letter ISO-4217 code with two decimal places");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            problems.Add($"{SectionName}:BaseUrl must be an absolute http(s) URL");
        return problems;
    }

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();
}

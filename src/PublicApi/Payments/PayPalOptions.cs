using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section. Nothing here has a built-in default value.</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional. When set, used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns a description of every problem (names the key, never echoes a value).</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) problems.Add("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(ClientSecret)) problems.Add("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(Environment)) problems.Add("PayPal:Environment is not configured.");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            problems.Add("PayPal:Currency must be a 3-letter currency code.");

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                problems.Add("PayPal:BaseUrl must be an absolute http(s) URL when set.");
        }
        else if (!string.IsNullOrWhiteSpace(Environment) && !string.Equals(Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add("PayPal:Environment must be 'sandbox' unless PayPal:BaseUrl is set (the SDK declares no other environment).");
        }
        return problems;
    }

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();
}

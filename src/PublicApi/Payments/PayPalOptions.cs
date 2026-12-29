using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section. No value is defaulted or hard-coded here.</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional override; when set it is used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Names (never values) of settings that are missing or invalid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) problems.Add("PayPal:ClientId is not configured");
        if (string.IsNullOrWhiteSpace(ClientSecret)) problems.Add("PayPal:ClientSecret is not configured");
        if (string.IsNullOrWhiteSpace(Environment))
            problems.Add("PayPal:Environment is not configured");
        else if (!string.Equals(Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            problems.Add("PayPal:Environment must be 'Sandbox' (the only environment the PayPal SDK declares)");
        if (string.IsNullOrWhiteSpace(Currency))
            problems.Add("PayPal:Currency is not configured");
        else if (Currency.Trim().Length != 3 || !Currency.Trim().All(char.IsLetter))
            problems.Add("PayPal:Currency must be a 3-letter ISO-4217 code");
        else if (Array.Exists(new[] { "JPY", "HUF", "TWD" }, c => string.Equals(c, Currency.Trim(), StringComparison.OrdinalIgnoreCase)))
            problems.Add("PayPal:Currency must be a 2-decimal currency");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            problems.Add("PayPal:BaseUrl must be an absolute http(s) URL");
        return problems;
    }

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();
}

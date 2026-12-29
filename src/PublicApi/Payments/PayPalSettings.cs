using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section. No value is defaulted or hard-coded.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    // Currencies PayPal prices in whole units; the integration formats amounts with two decimals only.
    private static readonly HashSet<string> NonTwoDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
        { "JPY", "HUF", "TWD", "BHD", "KWD", "JOD", "OMR", "TND", "CLP", "ISK", "KRW", "VND" };

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional. When set it is the API base address for every PayPal call, including the token request.</summary>
    public string? BaseUrl { get; set; }

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();

    /// <summary>Throws (naming the missing key, never a value) so the host refuses to start with a bad configuration.</summary>
    public void Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) problems.Add($"{SectionName}:ClientId is not configured");
        if (string.IsNullOrWhiteSpace(ClientSecret)) problems.Add($"{SectionName}:ClientSecret is not configured");
        if (string.IsNullOrWhiteSpace(Currency)
            || Currency.Trim().Length != 3
            || !Currency.Trim().All(char.IsLetter))
            problems.Add($"{SectionName}:Currency must be a 3-letter ISO currency code");
        else if (NonTwoDecimalCurrencies.Contains(Currency.Trim()))
            problems.Add($"{SectionName}:Currency uses a minor-unit scale other than 2, which this integration does not support");

        var hasBaseUrl = !string.IsNullOrWhiteSpace(BaseUrl);
        if (hasBaseUrl)
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                problems.Add($"{SectionName}:BaseUrl must be an absolute http(s) URL");
        }
        else if (!string.Equals(Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
        {
            // The SDK in use declares only a sandbox environment; any other target must be given as BaseUrl.
            problems.Add($"{SectionName}:Environment must be 'sandbox' (or set {SectionName}:BaseUrl)");
        }

        if (problems.Count > 0)
            throw new InvalidOperationException("Invalid PayPal configuration: " + string.Join("; ", problems) + ".");
    }

    public static string FormatAmount(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

    public static decimal ParseAmount(string value) => decimal.Parse(value, NumberStyles.Number, CultureInfo.InvariantCulture);
}

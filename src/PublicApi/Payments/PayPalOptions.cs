using System.Linq;
using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section (user-secrets / environment in deployments).</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional override used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }
    /// <summary>Optional prefix of the invoice ids sent to PayPal (default "eshop"); set per deployment when several share one merchant account.</summary>
    public string? InvoicePrefix { get; set; }

    /// <summary>Returns the problems with the configuration (key names only, never values).</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) errors.Add("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(ClientSecret)) errors.Add("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3 || !Currency.Trim().All(char.IsLetter))
            errors.Add("PayPal:Currency must be a 3-letter ISO currency code.");
        else if (ZeroDecimalCurrencies.Contains(Currency.Trim().ToUpperInvariant()))
            errors.Add("PayPal:Currency: zero-decimal currencies are not supported.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)))
            errors.Add("PayPal:BaseUrl must be an absolute http(s) URL when set.");
        // The SDK only declares a sandbox host; any other environment needs an explicit BaseUrl.
        var env = (Environment ?? "sandbox").Trim();
        if (!env.Equals("sandbox", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(BaseUrl))
            errors.Add("PayPal:Environment other than 'sandbox' requires PayPal:BaseUrl.");
        return errors;
    }

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();

    private static readonly HashSet<string> ZeroDecimalCurrencies = new() { "JPY", "HUF", "TWD" };
}

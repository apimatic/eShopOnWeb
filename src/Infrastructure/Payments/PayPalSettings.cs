using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }
}

public class PayPalSettingsValidator : IValidateOptions<PayPalSettings>
{
    // Currencies with other than two minor-unit digits: amounts here are formatted to the cent.
    private static readonly HashSet<string> NonCentCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "JPY", "HUF", "TWD", "BIF", "CLP", "DJF", "GNF", "ISK", "KMF", "KRW", "PYG", "RWF", "UGX", "UYI", "VND", "VUV", "XAF", "XOF", "XPF",
        "BHD", "IQD", "JOD", "KWD", "LYD", "OMR", "TND"
    };

    public ValidateOptionsResult Validate(string? name, PayPalSettings o)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(o.ClientId)) errors.Add("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(o.ClientSecret)) errors.Add("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(o.Currency)) errors.Add("PayPal:Currency is not configured.");
        else if (o.Currency.Trim().Length != 3) errors.Add("PayPal:Currency must be a 3-letter ISO 4217 code.");
        else if (NonCentCurrencies.Contains(o.Currency.Trim())) errors.Add("PayPal:Currency must be a two-decimal currency.");

        var hasBaseUrl = !string.IsNullOrWhiteSpace(o.BaseUrl);
        if (hasBaseUrl && !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)))
            errors.Add("PayPal:BaseUrl must be an absolute http(s) URL when set.");
        if (string.IsNullOrWhiteSpace(o.Environment))
        {
            if (!hasBaseUrl) errors.Add("PayPal:Environment is not configured.");
        }
        else if (!string.Equals(o.Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase) && !hasBaseUrl)
        {
            errors.Add("PayPal:Environment must be 'sandbox' unless PayPal:BaseUrl is set (the SDK declares only a sandbox environment).");
        }
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

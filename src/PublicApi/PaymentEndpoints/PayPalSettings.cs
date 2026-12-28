using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Bound from the <c>PayPal:</c> configuration section. No values are defaulted or hard-coded.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional override, used verbatim as the API base address for every PayPal call (token request included).</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Fail-fast validation; messages name the config key, never the value.</summary>
public class PayPalSettingsValidator : IValidateOptions<PayPalSettings>
{
    public ValidateOptionsResult Validate(string? name, PayPalSettings o)
    {
        var errors = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ClientId)) errors.Add("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(o.ClientSecret)) errors.Add("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(o.Currency) || o.Currency.Trim().Length != 3)
            errors.Add("PayPal:Currency must be a 3-letter ISO currency code.");
        var hasBaseUrl = !string.IsNullOrWhiteSpace(o.BaseUrl);
        if (hasBaseUrl)
        {
            if (!Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
                errors.Add("PayPal:BaseUrl must be an absolute http(s) URL when set.");
        }
        else if (!string.Equals(o.Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("PayPal:Environment must be 'sandbox' (the only environment the SDK declares) unless PayPal:BaseUrl is set.");
        }
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

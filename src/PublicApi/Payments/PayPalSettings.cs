using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal:" configuration section. Nothing here has a hard-coded value.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional. When set, used verbatim as the API base address for every PayPal call, including the token request.</summary>
    public string? BaseUrl { get; set; }
}

public class PayPalSettingsValidator : IValidateOptions<PayPalSettings>
{
    public ValidateOptionsResult Validate(string? name, PayPalSettings o)
    {
        var errors = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ClientId)) errors.Add("PayPal:ClientId is not configured (set it via user-secrets or the PAYPAL_CLIENT_ID-fed environment).");
        if (string.IsNullOrWhiteSpace(o.ClientSecret)) errors.Add("PayPal:ClientSecret is not configured (set it via user-secrets or the PAYPAL_CLIENT_SECRET-fed environment).");
        if (string.IsNullOrWhiteSpace(o.Environment) || !o.Environment.Trim().Equals("sandbox", StringComparison.OrdinalIgnoreCase))
            errors.Add("PayPal:Environment must be 'sandbox' (the only environment the PayPal SDK declares).");
        if (string.IsNullOrWhiteSpace(o.Currency) || o.Currency.Trim().Length != 3)
            errors.Add("PayPal:Currency must be a 3-letter ISO currency code.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) &&
            !(Uri.TryCreate(o.BaseUrl.Trim(), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            errors.Add("PayPal:BaseUrl, when set, must be an absolute http(s) URL.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.PayPal;

/// <summary>Bound from the "PayPal" configuration section. No value has a default that works without being configured.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    /// <summary>Only "sandbox" is supported by the SDK.</summary>
    public string? Environment { get; set; }
    /// <summary>ISO-4217 code every order is charged in.</summary>
    public string? Currency { get; set; }
    /// <summary>Optional. When set it is used as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }
}

public sealed class PayPalSettingsValidator : IValidateOptions<PayPalSettings>
{
    public ValidateOptionsResult Validate(string? name, PayPalSettings o)
    {
        var errors = new List<string>();
        // Never echo a value: only the key names are reported.
        if (string.IsNullOrWhiteSpace(o.ClientId)) errors.Add("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(o.ClientSecret)) errors.Add("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(o.Environment)) errors.Add("PayPal:Environment is not configured.");
        else if (!string.Equals(o.Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            errors.Add("PayPal:Environment must be 'sandbox'; the PayPal SDK in use targets the sandbox only.");
        if (string.IsNullOrWhiteSpace(o.Currency) || o.Currency.Trim().Length != 3 || !o.Currency.Trim().All(char.IsLetter))
            errors.Add("PayPal:Currency must be a 3-letter ISO-4217 code.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) &&
            !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            errors.Add("PayPal:BaseUrl must be an absolute http(s) URL when set.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

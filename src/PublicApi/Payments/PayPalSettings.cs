using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal:" configuration section. No value is hard-coded anywhere.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    /// <summary>The PayPal SDK exposes a single environment, "Sandbox".</summary>
    public string Environment { get; set; } = string.Empty;
    /// <summary>ISO-4217 currency code for every amount.</summary>
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional. When set it is the API base address for every PayPal call (token request included), verbatim.</summary>
    public string? BaseUrl { get; set; }
}

public class PayPalSettingsValidator : IValidateOptions<PayPalSettings>
{
    public ValidateOptionsResult Validate(string? name, PayPalSettings o)
    {
        var errors = new List<string>();
        // Every part of the credential is checked on its own; values are never echoed.
        if (string.IsNullOrWhiteSpace(o.ClientId)) errors.Add("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(o.ClientSecret)) errors.Add("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(o.Currency) || o.Currency.Trim().Length != 3)
            errors.Add("PayPal:Currency is not configured (a 3-letter ISO-4217 code is required).");
        if (string.IsNullOrWhiteSpace(o.Environment))
            errors.Add("PayPal:Environment is not configured.");
        else if (!string.Equals(o.Environment.Trim(), "Sandbox", StringComparison.OrdinalIgnoreCase))
            errors.Add("PayPal:Environment must be 'Sandbox' (the only environment the PayPal SDK declares).");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) && !Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _))
            errors.Add("PayPal:BaseUrl must be an absolute URL when set.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

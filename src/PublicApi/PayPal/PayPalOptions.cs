using System;
using Microsoft.Extensions.Options;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>Bound from the "PayPal:" configuration section.</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional override; used verbatim as the API base address for every PayPal call (incl. token).</summary>
    public string? BaseUrl { get; set; }
}

public sealed class PayPalOptionsValidator : IValidateOptions<PayPalOptions>
{
    public ValidateOptionsResult Validate(string? name, PayPalOptions o)
    {
        var errors = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ClientId)) errors.Add("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(o.ClientSecret)) errors.Add("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(o.Environment)) errors.Add("PayPal:Environment is not configured.");
        else if (!string.Equals(o.Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            errors.Add("PayPal:Environment must be 'sandbox' (the only environment the SDK declares).");
        if (string.IsNullOrWhiteSpace(o.Currency) || o.Currency.Trim().Length != 3)
            errors.Add("PayPal:Currency must be a 3-letter currency code.");
        else if (Array.IndexOf(new[] { "JPY", "HUF", "TWD" }, o.Currency.Trim().ToUpperInvariant()) >= 0)
            errors.Add("PayPal:Currency must be a 2-decimal currency.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) &&
            !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
            errors.Add("PayPal:BaseUrl must be an absolute http(s) URL when set.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

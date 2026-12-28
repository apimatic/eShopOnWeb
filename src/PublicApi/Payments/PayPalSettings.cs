using System;
using System.Linq;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal:" configuration section.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional override used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }
}

public class PayPalSettingsValidator : IValidateOptions<PayPalSettings>
{
    public ValidateOptionsResult Validate(string? name, PayPalSettings o)
    {
        var errors = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ClientId)) errors.Add("PayPal:ClientId is not configured (use dotnet user-secrets or another configuration source).");
        if (string.IsNullOrWhiteSpace(o.ClientSecret)) errors.Add("PayPal:ClientSecret is not configured (use dotnet user-secrets or another configuration source).");
        if (string.IsNullOrWhiteSpace(o.Currency) || o.Currency.Trim().Length != 3 || !o.Currency.Trim().All(char.IsLetter))
            errors.Add("PayPal:Currency must be a 3-letter ISO currency code.");
        if (!string.Equals(o.Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            errors.Add("PayPal:Environment must be 'Sandbox' (the only environment this integration targets).");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) &&
            !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            errors.Add("PayPal:BaseUrl, when set, must be an absolute http(s) URL.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

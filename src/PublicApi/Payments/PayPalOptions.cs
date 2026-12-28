using System;
using System.Linq;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal:" configuration section.</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional override, used verbatim as the API base address for every PayPal call (token request included).</summary>
    public string? BaseUrl { get; set; }

    public bool IsSandbox => string.Equals(Environment, "Sandbox", StringComparison.OrdinalIgnoreCase);
}

public sealed class PayPalOptionsValidator : IValidateOptions<PayPalOptions>
{
    public ValidateOptionsResult Validate(string? name, PayPalOptions o)
    {
        var errors = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ClientId)) errors.Add("PayPal:ClientId is missing.");
        if (string.IsNullOrWhiteSpace(o.ClientSecret)) errors.Add("PayPal:ClientSecret is missing.");
        if (string.IsNullOrWhiteSpace(o.Environment)) errors.Add("PayPal:Environment is missing.");
        else if (!o.IsSandbox && string.IsNullOrWhiteSpace(o.BaseUrl))
            errors.Add("PayPal:Environment is not 'Sandbox': the SDK only ships a sandbox environment, so PayPal:BaseUrl must be set.");
        if (string.IsNullOrWhiteSpace(o.Currency) || o.Currency.Trim().Length != 3 || !o.Currency.Trim().All(char.IsLetter))
            errors.Add("PayPal:Currency must be a 3-letter ISO currency code.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl)
            && !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            errors.Add("PayPal:BaseUrl must be an absolute http(s) URL.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

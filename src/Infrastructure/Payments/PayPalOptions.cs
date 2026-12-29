using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>Bound from the "PayPal" configuration section (user-secrets / environment / appsettings).</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional override. When set it is the API base for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    public bool IsSandbox => string.Equals(Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Fail-fast validation: the host refuses to start on missing/blank settings. Messages name keys, never values.</summary>
public class PayPalOptionsValidator : IValidateOptions<PayPalOptions>
{
    public ValidateOptionsResult Validate(string? name, PayPalOptions o)
    {
        var failures = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ClientId)) failures.Add("PayPal:ClientId is not configured (set it via user-secrets or environment).");
        if (string.IsNullOrWhiteSpace(o.ClientSecret)) failures.Add("PayPal:ClientSecret is not configured (set it via user-secrets or environment).");
        if (string.IsNullOrWhiteSpace(o.Environment)) failures.Add("PayPal:Environment is not configured.");
        if (string.IsNullOrWhiteSpace(o.Currency) || o.Currency.Trim().Length != 3)
            failures.Add("PayPal:Currency must be a 3-letter ISO 4217 currency code.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl))
        {
            if (!Uri.TryCreate(o.BaseUrl.Trim(), UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
                failures.Add("PayPal:BaseUrl must be an absolute http(s) URL when set.");
        }
        else if (!string.IsNullOrWhiteSpace(o.Environment) && !o.IsSandbox)
        {
            failures.Add("PayPal:Environment must be 'sandbox' unless PayPal:BaseUrl is set (the SDK only declares a sandbox server).");
        }
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

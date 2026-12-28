using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal" configuration section. No value is hard-coded anywhere.</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional: used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional tuning: total time budget for one PayPal call, in seconds.</summary>
    public int CallBudgetSeconds { get; set; } = 45;
    /// <summary>Optional: treat an authorization older than this many minutes as stale and renew it before capture
    /// (default: only an authorization past its PayPal expiry time is renewed).</summary>
    public int? ReauthorizeAfterMinutes { get; set; }
    /// <summary>Optional tuning: per-attempt timeout, in seconds.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 20;

    /// <summary>
    /// Binds the PayPal section. The PAYPAL_* environment variables are honoured as a fallback for any
    /// key the section leaves empty, so a deployment can supply either.
    /// </summary>
    public static PayPalOptions Load(IConfiguration configuration)
    {
        var o = new PayPalOptions();
        configuration.GetSection(SectionName).Bind(o);
        o.ClientId = First(o.ClientId, "PAYPAL_CLIENT_ID");
        o.ClientSecret = First(o.ClientSecret, "PAYPAL_CLIENT_SECRET");
        o.Environment = First(o.Environment, "PAYPAL_ENVIRONMENT");
        o.Currency = First(o.Currency, "PAYPAL_CURRENCY");
        o.BaseUrl = string.IsNullOrWhiteSpace(o.BaseUrl) ? null : o.BaseUrl.Trim();
        o.Currency = o.Currency.Trim().ToUpperInvariant();
        return o;
    }

    private static string First(string configured, string envName) =>
        !string.IsNullOrWhiteSpace(configured) ? configured.Trim() : (System.Environment.GetEnvironmentVariable(envName) ?? string.Empty).Trim();

    /// <summary>Fail-fast validation: names the missing key, never echoes a value.</summary>
    public void Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) problems.Add("PayPal:ClientId is not configured");
        if (string.IsNullOrWhiteSpace(ClientSecret)) problems.Add("PayPal:ClientSecret is not configured");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Length != 3) problems.Add("PayPal:Currency must be a 3-letter ISO code");
        if (!string.Equals(Environment, "Sandbox", StringComparison.OrdinalIgnoreCase))
            problems.Add("PayPal:Environment must be 'Sandbox' (the only environment the PayPal SDK declares)");
        if (BaseUrl is not null && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            problems.Add("PayPal:BaseUrl must be an absolute URL when set");
        if (CallBudgetSeconds < 1 || AttemptTimeoutSeconds < 1)
            problems.Add("PayPal:CallBudgetSeconds / PayPal:AttemptTimeoutSeconds must be positive");
        if (problems.Count > 0)
            throw new InvalidOperationException("PayPal configuration is invalid: " + string.Join("; ", problems) + ".");
    }
}

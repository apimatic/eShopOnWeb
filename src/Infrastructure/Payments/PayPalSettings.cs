using System;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>Bound from the "PayPal" configuration section.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    /// <summary>"sandbox" (default SDK host) or "live".</summary>
    public string? Environment { get; set; }
    /// <summary>ISO-4217 code every amount is charged in.</summary>
    public string? Currency { get; set; }
    /// <summary>Optional. When set it is the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();

    public static string? Validate(PayPalSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ClientId)) return "PayPal:ClientId is not configured.";
        if (string.IsNullOrWhiteSpace(s.ClientSecret)) return "PayPal:ClientSecret is not configured.";
        if (string.IsNullOrWhiteSpace(s.Environment)) return "PayPal:Environment is not configured.";
        if (string.IsNullOrWhiteSpace(s.Currency)) return "PayPal:Currency is not configured.";
        if (s.Currency.Trim().Length != 3) return "PayPal:Currency must be a three-letter ISO-4217 code.";
        var env = s.Environment.Trim().ToLowerInvariant();
        if (env is not ("sandbox" or "live" or "production"))
            return "PayPal:Environment must be 'sandbox' or 'live'.";
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) &&
            !(Uri.TryCreate(s.BaseUrl.Trim(), UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http")))
            return "PayPal:BaseUrl must be an absolute http(s) URL.";
        return null;
    }
}

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal:" configuration section. Nothing here has a hard-coded value.</summary>
public sealed class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional. When set it is used verbatim as the API base address for every call, token request included.</summary>
    public string? BaseUrl { get; set; }

    // Currencies whose minor unit is not 2 decimals: amounts are formatted with 2 places, so refuse them.
    private static readonly HashSet<string> NonTwoDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
        { "JPY", "HUF", "TWD", "BHD", "KWD", "OMR", "JOD", "TND", "CLP", "ISK", "KRW", "VND" };

    public static PayPalSettings Load(IConfiguration configuration)
    {
        var s = configuration.GetSection(SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        s.Validate();
        return s;
    }

    /// <summary>Throws at startup naming the config key (never the value) that is wrong.</summary>
    public void Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) errors.Add("PayPal:ClientId is not configured");
        if (string.IsNullOrWhiteSpace(ClientSecret)) errors.Add("PayPal:ClientSecret is not configured");
        if (string.IsNullOrWhiteSpace(Currency)) errors.Add("PayPal:Currency is not configured");
        else if (Currency.Trim().Length != 3 || NonTwoDecimalCurrencies.Contains(Currency.Trim()))
            errors.Add("PayPal:Currency must be a 3-letter currency code with 2 minor-unit digits");
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!string.Equals(Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
                errors.Add("PayPal:Environment must be 'sandbox' (the only environment the SDK declares) unless PayPal:BaseUrl is set");
        }
        else if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            errors.Add("PayPal:BaseUrl must be an absolute http(s) URL");

        if (errors.Count > 0)
            throw new InvalidOperationException("Invalid PayPal configuration: " + string.Join("; ", errors) +
                ". Set them via environment variables (PayPal__ClientId ...) or dotnet user-secrets.");
    }
}

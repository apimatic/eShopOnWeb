using System;
using System.Linq;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal" configuration section.</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional. When set it is the API base address for every PayPal call, used verbatim.</summary>
    public string? BaseUrl { get; set; }

    // Currencies whose minor-unit exponent is not 2; amounts here are formatted with 2 decimals.
    private static readonly string[] NonTwoDecimalCurrencies =
        { "JPY", "HUF", "TWD", "BHD", "KWD", "JOD", "OMR", "TND", "CLP", "ISK", "KRW", "VND" };

    /// <summary>Loads and validates the settings. Throws (so the host refuses to start) on anything missing.</summary>
    public static PayPalOptions Load(IConfiguration configuration)
    {
        var o = new PayPalOptions();
        configuration.GetSection(SectionName).Bind(o);
        o.Currency = o.Currency?.Trim().ToUpperInvariant() ?? string.Empty;
        o.BaseUrl = string.IsNullOrWhiteSpace(o.BaseUrl) ? null : o.BaseUrl.Trim();

        if (string.IsNullOrWhiteSpace(o.ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(o.ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(o.Currency))
            throw new InvalidOperationException("PayPal:Currency is not configured.");
        if (o.Currency.Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter ISO 4217 code.");
        if (NonTwoDecimalCurrencies.Contains(o.Currency))
            throw new InvalidOperationException($"PayPal:Currency {o.Currency} does not use 2 decimal places, which this integration assumes.");
        if (o.BaseUrl is null && !string.Equals(o.Environment, "Sandbox", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "PayPal:Environment must be 'Sandbox' (the only environment the SDK declares); any other environment requires PayPal:BaseUrl.");
        if (o.BaseUrl is not null && !Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("PayPal:BaseUrl is not an absolute URL.");
        return o;
    }
}

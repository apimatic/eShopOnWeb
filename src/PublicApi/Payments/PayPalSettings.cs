using System;
using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal:" configuration section. Values are never hard-coded.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional override; used verbatim as the API base address for every PayPal call, including the token request.</summary>
    public string? BaseUrl { get; set; }

    public static PayPalSettings Load(IConfiguration configuration)
    {
        var s = new PayPalSettings();
        configuration.GetSection(SectionName).Bind(s);
        s.Validate();
        return s;
    }

    /// <summary>Fails fast (host refuses to start) when configuration is unusable. Never echoes values.</summary>
    public void Validate()
    {
        static void Need(string v, string key)
        {
            if (string.IsNullOrWhiteSpace(v))
                throw new InvalidOperationException($"PayPal:{key} is not configured. Set it via user-secrets or your secret store before starting the app.");
        }
        Need(ClientId, nameof(ClientId));
        Need(ClientSecret, nameof(ClientSecret));
        Need(Environment, nameof(Environment));
        Need(Currency, nameof(Currency));

        // The generated SDK only declares a sandbox environment.
        if (!string.Equals(Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PayPal:Environment must be 'sandbox'; the PayPal SDK declares no other environment.");

        Currency = Currency.Trim().ToUpperInvariant();
        if (Currency.Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter ISO currency code.");
        // Amounts are formatted with two decimals.
        var zeroOrThreeDecimal = new[] { "JPY", "HUF", "TWD", "KRW", "BHD", "KWD", "OMR", "JOD", "TND" };
        if (Array.IndexOf(zeroOrThreeDecimal, Currency) >= 0)
            throw new InvalidOperationException("PayPal:Currency must be a two-decimal currency.");

        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException("PayPal:BaseUrl must be an absolute http(s) URL when set.");
    }

    public string Money(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero).ToString("F2", CultureInfo.InvariantCulture);
}

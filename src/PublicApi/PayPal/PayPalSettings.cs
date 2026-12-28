using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>Bound from the "PayPal:" configuration section. Secrets come from user-secrets / env, never from files.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    public string Environment { get; set; } = "Sandbox";
    public string Currency { get; set; } = "";
    public string? BaseUrl { get; set; }

    /// <summary>Fail fast at startup. Never echoes values.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("PayPal:Environment is not configured.");
        if (!string.Equals(Environment, "Sandbox", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException(
                "PayPal:Environment must be 'Sandbox' (the only environment the SDK declares) unless PayPal:BaseUrl is set.");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter ISO currency code.");
        if (Currency.Trim().ToUpperInvariant() is "JPY" or "HUF" or "TWD" or "KRW" or "BHD" or "KWD" or "JOD" or "OMR" or "TND")
            throw new InvalidOperationException("PayPal:Currency must be a 2-decimal currency.");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException("PayPal:BaseUrl must be an absolute http(s) URL when set.");
    }

    public string CurrencyCode => Currency.Trim().ToUpperInvariant();
}

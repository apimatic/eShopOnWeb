using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Settings from the "PayPal:" configuration section. Nothing here has a hard-coded value.</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional. When set it is used verbatim as the API base for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Binds the section; a key left unset falls back to the matching PAYPAL_* environment variable
    /// (PayPal:ClientId from PAYPAL_CLIENT_ID, and so on). Fails fast on anything missing or unusable.
    /// </summary>
    public static PayPalOptions Load(IConfiguration configuration)
    {
        var o = new PayPalOptions();
        configuration.GetSection(SectionName).Bind(o);
        o.ClientId = Pick(o.ClientId, "PAYPAL_CLIENT_ID");
        o.ClientSecret = Pick(o.ClientSecret, "PAYPAL_CLIENT_SECRET");
        o.Environment = Pick(o.Environment, "PAYPAL_ENVIRONMENT");
        o.Currency = Pick(o.Currency, "PAYPAL_CURRENCY").ToUpperInvariant();
        o.BaseUrl = string.IsNullOrWhiteSpace(o.BaseUrl) ? null : o.BaseUrl.Trim();

        Require(o.ClientId, "PayPal:ClientId");
        Require(o.ClientSecret, "PayPal:ClientSecret");
        Require(o.Environment, "PayPal:Environment");
        Require(o.Currency, "PayPal:Currency");
        if (o.Currency.Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter ISO 4217 code.");
        // The SDK declares only a sandbox environment; any other host must come in through PayPal:BaseUrl.
        if (o.BaseUrl is null && !o.Environment.Equals("sandbox", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "PayPal:Environment must be 'sandbox' unless PayPal:BaseUrl supplies the API base address.");
        return o;
    }

    private static string Pick(string? configured, string envVar) =>
        !string.IsNullOrWhiteSpace(configured) ? configured.Trim() : (System.Environment.GetEnvironmentVariable(envVar) ?? string.Empty).Trim();

    private static void Require(string value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"{key} is not configured. Set it with dotnet user-secrets or the environment before starting.");
    }
}

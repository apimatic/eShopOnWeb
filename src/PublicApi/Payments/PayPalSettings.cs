using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section. No value is ever defaulted in code.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional. When set it is used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Fails startup (naming only the config keys, never values) when anything the integration needs is missing.
    /// </summary>
    public static PayPalSettings LoadAndValidate(IConfiguration configuration)
    {
        var settings = configuration.GetSection(SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(settings.ClientId)) missing.Add("PayPal:ClientId");
        if (string.IsNullOrWhiteSpace(settings.ClientSecret)) missing.Add("PayPal:ClientSecret");
        if (string.IsNullOrWhiteSpace(settings.Environment)) missing.Add("PayPal:Environment");
        if (string.IsNullOrWhiteSpace(settings.Currency)) missing.Add("PayPal:Currency");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"PayPal is not configured: {string.Join(", ", missing)} must be set (user-secrets, environment or other configuration source).");
        }

        settings.Currency = settings.Currency.Trim().ToUpperInvariant();
        if (settings.Currency.Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter ISO 4217 code.");

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException("PayPal:BaseUrl must be an absolute http(s) URL when set.");
        }
        else
        {
            settings.BaseUrl = null;
            // The SDK only declares a sandbox environment.
            if (!string.Equals(settings.Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("PayPal:Environment must be 'sandbox' (the only environment the SDK declares) unless PayPal:BaseUrl is set.");
        }
        return settings;
    }
}

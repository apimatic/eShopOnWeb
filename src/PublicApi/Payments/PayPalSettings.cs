using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Bound from the <c>PayPal:</c> configuration section. Credentials come from user-secrets or the
/// deployment's configuration — never from appsettings files.
/// </summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional. When set it is the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Falls back to the PAYPAL_* environment variables for a key the configuration does not supply, so a
    /// host that only exports those variables still binds the PayPal: section.
    /// </summary>
    public static void AddEnvironmentFallback(ConfigurationManager configuration)
    {
        var missing = new System.Collections.Generic.Dictionary<string, string?>();
        void Map(string key, string variable)
        {
            if (string.IsNullOrWhiteSpace(configuration[$"{SectionName}:{key}"]))
            {
                var value = System.Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrWhiteSpace(value)) missing[$"{SectionName}:{key}"] = value;
            }
        }
        Map(nameof(ClientId), "PAYPAL_CLIENT_ID");
        Map(nameof(ClientSecret), "PAYPAL_CLIENT_SECRET");
        Map(nameof(Environment), "PAYPAL_ENVIRONMENT");
        Map(nameof(Currency), "PAYPAL_CURRENCY");
        if (missing.Count > 0) configuration.AddInMemoryCollection(missing);
    }

    /// <summary>Refuses to start the host when a required setting is missing or blank. Never echoes values.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured (set it via user-secrets or the environment).");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured (set it via user-secrets or the environment).");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            throw new InvalidOperationException("PayPal:Currency is not configured or is not a 3-letter ISO 4217 code.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException("PayPal:BaseUrl must be an absolute http(s) URL when set.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("PayPal:Environment is not configured.");
        // The SDK only declares a sandbox environment: any other value must come with an explicit BaseUrl.
        if (!string.Equals(Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("PayPal:Environment is not 'sandbox' and PayPal:BaseUrl is not set; the SDK has no other built-in environment.");
    }

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();

    /// <summary>Number of minor-unit digits PayPal accepts for the configured currency.</summary>
    public int CurrencyDecimals => CurrencyCode is "JPY" or "HUF" or "TWD" ? 0 : 2;
}

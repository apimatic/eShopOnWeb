using System;
using System.Linq;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal:" configuration section.</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional. When set it is used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Currencies PayPal expresses without minor units; amounts here are always formatted with two decimals.</summary>
    private static readonly string[] UnsupportedCurrencies = { "JPY", "HUF", "TWD" };

    public static PayPalOptions Load(IConfiguration configuration)
    {
        var options = new PayPalOptions();
        configuration.GetSection(SectionName).Bind(options);

        // Deployments that only supply the plain PAYPAL_* environment variables still work: they fill any
        // value the PayPal: section left blank.
        options.ClientId = FirstNonBlank(options.ClientId, configuration["PAYPAL_CLIENT_ID"]);
        options.ClientSecret = FirstNonBlank(options.ClientSecret, configuration["PAYPAL_CLIENT_SECRET"]);
        options.Environment = FirstNonBlank(options.Environment, configuration["PAYPAL_ENVIRONMENT"]);
        options.Currency = FirstNonBlank(options.Currency, configuration["PAYPAL_CURRENCY"]).ToUpperInvariant();
        options.BaseUrl = string.IsNullOrWhiteSpace(options.BaseUrl) ? null : options.BaseUrl.Trim();
        options.Validate();
        return options;
    }

    private static string FirstNonBlank(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) ? a.Trim() : (b ?? string.Empty).Trim();

    /// <summary>Fails fast at startup; never echoes a value.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured (set it via user-secrets or PAYPAL_CLIENT_ID).");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured (set it via user-secrets or PAYPAL_CLIENT_SECRET).");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter ISO currency code.");
        if (UnsupportedCurrencies.Contains(Currency))
            throw new InvalidOperationException("PayPal:Currency is a zero-decimal currency, which this integration does not support.");
        if (!string.Equals(Environment, "sandbox", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PayPal:Environment must be 'sandbox'; the SDK declares no other environment.");
        if (BaseUrl is not null && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("PayPal:BaseUrl must be an absolute URL when set.");
    }
}

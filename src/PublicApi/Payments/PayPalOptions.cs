using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PayPalOptions
{
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public static void Validate(PayPalOptions options)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(options.ClientId)) missing.Add("PayPal:ClientId");
        if (string.IsNullOrWhiteSpace(options.ClientSecret)) missing.Add("PayPal:ClientSecret");
        if (string.IsNullOrWhiteSpace(options.Environment)) missing.Add("PayPal:Environment");
        if (string.IsNullOrWhiteSpace(options.Currency)) missing.Add("PayPal:Currency");

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"PayPal configuration is incomplete. Missing required configuration keys: {string.Join(", ", missing)}.");
        }

        if (!string.Equals(options.Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "PayPal:Environment must be 'sandbox'. This build targets the PayPal sandbox environment only.");
        }
    }
}

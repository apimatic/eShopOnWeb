using System;
namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public string GetBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl!.TrimEnd('/');
        }

        var environment = (Environment ?? string.Empty).Trim().ToLowerInvariant();
        return environment switch
        {
            "sandbox" => "https://api-m.sandbox.paypal.com",
            "live" or "production" => "https://api-m.paypal.com",
            _ => throw new InvalidOperationException("PayPal:Environment must be set to 'sandbox' or 'live', or PayPal:BaseUrl must be provided.")
        };
    }

    public string GetCurrency()
    {
        if (string.IsNullOrWhiteSpace(Currency))
        {
            throw new InvalidOperationException("PayPal:Currency is not configured.");
        }
        return Currency.Trim().ToUpperInvariant();
    }
}


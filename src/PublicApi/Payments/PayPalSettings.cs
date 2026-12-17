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
            return BaseUrl.Trim().TrimEnd('/');
        }

        var environment = Environment?.Trim();
        if (string.Equals(environment, "live", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.paypal.com";
        }

        if (string.Equals(environment, "sandbox", StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.sandbox.paypal.com";
        }

        throw new PaymentOperationException(
            503,
            "PAYPAL_NOT_CONFIGURED",
            "PayPal:Environment must be set to 'sandbox' or 'live', or PayPal:BaseUrl must be configured.");
    }

    public string GetCurrency()
    {
        if (string.IsNullOrWhiteSpace(Currency))
        {
            throw new PaymentOperationException(
                503,
                "PAYPAL_NOT_CONFIGURED",
                "PayPal:Currency is not configured.");
        }

        return Currency.Trim().ToUpperInvariant();
    }

    public void EnsureCredentials()
    {
        if (string.IsNullOrWhiteSpace(ClientId) || string.IsNullOrWhiteSpace(ClientSecret))
        {
            throw new PaymentOperationException(
                503,
                "PAYPAL_NOT_CONFIGURED",
                "PayPal:ClientId and PayPal:ClientSecret must be configured.");
        }
    }
}

using System;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public class PayPalSettings
{
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = "Sandbox";
    public string Currency { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
        {
            throw new InvalidOperationException("PayPal:ClientId is not configured. Set PAYPAL_CLIENT_ID or the PayPal:ClientId setting before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(ClientSecret))
        {
            throw new InvalidOperationException("PayPal:ClientSecret is not configured. Set PAYPAL_CLIENT_SECRET or the PayPal:ClientSecret setting before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(Currency))
        {
            throw new InvalidOperationException("PayPal:Currency is not configured. Set PAYPAL_CURRENCY or the PayPal:Currency setting before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(Environment))
        {
            throw new InvalidOperationException("PayPal:Environment is not configured. Set PAYPAL_ENVIRONMENT or the PayPal:Environment setting before starting the app.");
        }

        if (!string.Equals(Environment, "Sandbox", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("PayPal:Environment must be Sandbox for this integration.");
        }
    }
}

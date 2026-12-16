using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    public string? BaseUrl { get; set; }

    public string EffectiveCurrency
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Currency))
            {
                throw new InvalidOperationException("PayPal:Currency is not configured.");
            }

            return Currency.Trim().ToUpperInvariant();
        }
    }

    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl.Trim().TrimEnd('/');
        }

        if (string.Equals(Environment, "sandbox", System.StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.sandbox.paypal.com";
        }

        if (string.Equals(Environment, "live", System.StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Environment, "production", System.StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.paypal.com";
        }

        throw new InvalidOperationException(
            "PayPal:Environment must be 'sandbox' or 'live', or PayPal:BaseUrl must be set.");
    }
}

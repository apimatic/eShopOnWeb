namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl.TrimEnd('/');
        }

        if (string.Equals(Environment, "live", System.StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Environment, "production", System.StringComparison.OrdinalIgnoreCase))
        {
            return "https://api-m.paypal.com";
        }

        return "https://api-m.sandbox.paypal.com";
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
        {
            throw new PaymentConfigurationException("PayPal:ClientId is not configured.");
        }

        if (string.IsNullOrWhiteSpace(ClientSecret))
        {
            throw new PaymentConfigurationException("PayPal:ClientSecret is not configured.");
        }

        if (string.IsNullOrWhiteSpace(Currency))
        {
            throw new PaymentConfigurationException("PayPal:Currency is not configured.");
        }
    }
}

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    public string? BaseUrl { get; set; }

    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl.TrimEnd('/');
        }

        var environment = (Environment ?? string.Empty).Trim().ToLowerInvariant();
        return environment switch
        {
            "sandbox" => "https://api-m.sandbox.paypal.com",
            "live" or "production" => "https://api-m.paypal.com",
            _ => throw new PayPalConfigurationException(
                "PayPal:Environment must be 'sandbox' or 'live' (or PayPal:BaseUrl must be configured).")
        };
    }

    public string RequireCurrency()
    {
        if (string.IsNullOrWhiteSpace(Currency))
        {
            throw new PayPalConfigurationException("PayPal:Currency is not configured.");
        }

        return Currency.Trim().ToUpperInvariant();
    }

    public (string ClientId, string ClientSecret) RequireCredentials()
    {
        if (string.IsNullOrWhiteSpace(ClientId) || string.IsNullOrWhiteSpace(ClientSecret))
        {
            throw new PayPalConfigurationException("PayPal:ClientId and PayPal:ClientSecret are not configured.");
        }

        return (ClientId, ClientSecret);
    }
}

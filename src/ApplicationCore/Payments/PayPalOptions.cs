namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class PayPalOptions
{
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
}

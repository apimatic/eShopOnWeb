namespace Microsoft.eShopWeb.PublicApi.Configuration;

public class PayPalSettings
{
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = "sandbox";
    public string Currency { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }
}

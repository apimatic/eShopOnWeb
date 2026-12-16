namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalOptions
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    public string? BaseUrl { get; set; }
}

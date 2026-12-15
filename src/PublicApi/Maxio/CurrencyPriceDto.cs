namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class CurrencyPriceDto
{
    public int? Id { get; set; }
    public string? Currency { get; set; }
    public double? Price { get; set; }
    public string? Role { get; set; }
    public int? ProductPricePointId { get; set; }
}

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class RefreshDebtsRequest : BaseRequest
{
    public RefreshDebtsRequest(string? shopperName)
    {
        ShopperName = shopperName;
    }

    public string? ShopperName { get; }
}

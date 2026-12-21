namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class ListDebtsRequest : BaseRequest
{
    public ListDebtsRequest(string? shopperName)
    {
        ShopperName = shopperName;
    }

    public string? ShopperName { get; }
}

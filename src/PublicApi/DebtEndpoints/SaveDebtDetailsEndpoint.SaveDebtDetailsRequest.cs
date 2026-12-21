namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class SaveDebtDetailsRequest : BaseRequest
{
    public SaveDebtDetailsRequest(string? shopperName, string debtId, DebtDetailsDto? details)
    {
        ShopperName = shopperName;
        DebtId = debtId;
        Details = details;
    }

    public string? ShopperName { get; }
    public string DebtId { get; }
    public DebtDetailsDto? Details { get; }
}

using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class MakeDebtsPayableRequest : BaseRequest
{
    /// <summary>Each debt that needed details: its debtId and any of accountNumber, billingAddress and cardExpiry.</summary>
    public List<PayableDebtDto>? Debts { get; set; }

    [JsonIgnore]
    public string? ShopperName { get; set; }
}

using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class MakeDebtsPayableRequest : DebtRequest
{
    /// <summary>Each debt that needed details: its <c>debtId</c> and the same fields as the details endpoint.</summary>
    public List<PayableDebtInput>? Debts { get; set; }
}

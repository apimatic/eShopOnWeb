using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class MakeDebtsPayableRequest : DebtRequest
{
    public List<PayableDebtInput>? Debts { get; set; }
}

/// <summary>The details a shopper entered for one debt.</summary>
public class PayableDebtInput : DebtDetailsInput
{
    public string? DebtId { get; set; }
}

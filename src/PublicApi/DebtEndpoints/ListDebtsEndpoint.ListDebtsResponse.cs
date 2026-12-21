using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>The shopper's debts. Also the answer of a balance refresh.</summary>
public class ListDebtsResponse : BaseResponse
{
    public ListDebtsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ListDebtsResponse()
    {
    }

    public List<DebtDto> Debts { get; set; } = new();
}

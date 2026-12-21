using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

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

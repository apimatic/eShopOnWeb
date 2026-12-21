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

    public IReadOnlyList<DebtDto> Debts { get; set; } = new List<DebtDto>();
}

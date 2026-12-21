using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class MakeDebtsPayableResponse : BaseResponse
{
    public MakeDebtsPayableResponse(Guid correlationId) : base(correlationId)
    {
    }

    public MakeDebtsPayableResponse()
    {
    }

    public List<PayableDebtResultDto> Debts { get; set; } = new();
}

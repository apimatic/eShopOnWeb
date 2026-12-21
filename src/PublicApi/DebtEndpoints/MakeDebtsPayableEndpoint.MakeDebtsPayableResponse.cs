using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class MakeDebtsPayableResponse : BaseResponse
{
    public MakeDebtsPayableResponse(Guid correlationId) : base(correlationId)
    {
    }

    public MakeDebtsPayableResponse()
    {
    }

    /// <summary>Every debt sent, in the order sent.</summary>
    public IReadOnlyList<PayableResult> Debts { get; set; } = new List<PayableResult>();
}

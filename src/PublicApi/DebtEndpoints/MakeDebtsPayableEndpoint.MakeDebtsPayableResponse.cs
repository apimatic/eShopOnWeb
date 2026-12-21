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

    /// <summary>Every debt sent, in the order sent.</summary>
    public List<PayableDebtResultDto> Debts { get; set; } = new();
}

public class PayableDebtResultDto
{
    public string DebtId { get; set; } = string.Empty;
    public bool Saved { get; set; }

    /// <summary>Why the details were not saved; null when they were.</summary>
    public string? Reason { get; set; }

    public bool CanBePaid { get; set; }
}

using System;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class SaveDebtDetailsResponse : BaseResponse
{
    public SaveDebtDetailsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SaveDebtDetailsResponse()
    {
    }

    public string DebtId { get; set; } = string.Empty;
    public bool Saved { get; set; }
}

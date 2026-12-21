using System;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class UpdateDebtDetailsResponse : BaseResponse
{
    public UpdateDebtDetailsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public UpdateDebtDetailsResponse()
    {
    }

    public string DebtId { get; set; } = string.Empty;
    public bool Saved { get; set; }

    /// <summary>The debt as Spinwheel shows it after the save; null if it could not be re-read.</summary>
    public DebtDto? Debt { get; set; }
}

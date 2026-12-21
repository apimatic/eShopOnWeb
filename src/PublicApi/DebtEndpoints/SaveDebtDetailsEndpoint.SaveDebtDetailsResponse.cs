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

    /// <summary>The debt as Spinwheel shows it after the save; null if it could not be read back.</summary>
    public DebtDto? Debt { get; set; }
}

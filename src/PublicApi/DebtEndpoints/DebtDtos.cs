using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class LinkRequest : BaseRequest
{
    public string? UserId { get; set; }
}

public class LinkResponse : BaseResponse
{
    public LinkResponse(System.Guid correlationId) : base(correlationId) { }
    public string UserId { get; set; } = "";
    public bool Linked { get; set; }
}

public class DebtDto
{
    public string DebtId { get; set; } = "";
    public string Type { get; set; } = "other";
    public decimal Balance { get; set; }
    public bool CanBePaid { get; set; }
    public List<string> Missing { get; set; } = new();

    public static DebtDto From(Debt d) => new()
    {
        DebtId = d.DebtId,
        Type = d.Type,
        Balance = d.Balance,
        CanBePaid = d.CanBePaid,
        Missing = d.Missing
    };
}

public class ListDebtsResponse : BaseResponse
{
    public ListDebtsResponse(System.Guid correlationId) : base(correlationId) { }
    public List<DebtDto> Debts { get; set; } = new();
}

public class SaveDetailsRequest : BaseRequest
{
    public string? AccountNumber { get; set; }
    public DebtAddress? BillingAddress { get; set; }
    public string? CardExpiry { get; set; }

    public DebtDetails ToDetails() => new() { AccountNumber = AccountNumber, BillingAddress = BillingAddress, CardExpiry = CardExpiry };
}

public class SaveDetailsResponse : BaseResponse
{
    public SaveDetailsResponse(System.Guid correlationId) : base(correlationId) { }
    public string DebtId { get; set; } = "";
    public bool Saved { get; set; }
}

public class PayableDebtRequest
{
    public string? DebtId { get; set; }
    public string? AccountNumber { get; set; }
    public DebtAddress? BillingAddress { get; set; }
    public string? CardExpiry { get; set; }
}

public class MakePayableRequest : BaseRequest
{
    public List<PayableDebtRequest>? Debts { get; set; }
}

public class PayableDebtResult
{
    public string DebtId { get; set; } = "";
    public bool Saved { get; set; }
    public string? Reason { get; set; }
    public bool CanBePaid { get; set; }
}

public class MakePayableResponse : BaseResponse
{
    public MakePayableResponse(System.Guid correlationId) : base(correlationId) { }
    public List<PayableDebtResult> Debts { get; set; } = new();
}

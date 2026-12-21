using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class LinkRequest : BaseRequest
{
    public string? UserId { get; set; }
}

public class LinkResponse : BaseResponse
{
    public LinkResponse(Guid correlationId) : base(correlationId) { }
    public LinkResponse() { }
    public string UserId { get; set; } = "";
}

public class ListDebtsResponse : BaseResponse
{
    public ListDebtsResponse(Guid correlationId) : base(correlationId) { }
    public ListDebtsResponse() { }
    public List<DebtDto> Debts { get; set; } = new();
}

public class SaveDetailsRequest : BaseRequest
{
    public string? AccountNumber { get; set; }
    public AddressDto? BillingAddress { get; set; }
    public string? CardExpiry { get; set; }

    public DebtDetails ToDetails() => new()
    {
        AccountNumber = AccountNumber,
        BillingAddress = BillingAddress,
        CardExpiry = CardExpiry
    };
}

public class SaveDetailsResponse : BaseResponse
{
    public SaveDetailsResponse(Guid correlationId) : base(correlationId) { }
    public SaveDetailsResponse() { }
    public string DebtId { get; set; } = "";
    public bool Saved { get; set; }
}

public class PayableDebtRequest
{
    public string? DebtId { get; set; }
    public string? AccountNumber { get; set; }
    public AddressDto? BillingAddress { get; set; }
    public string? CardExpiry { get; set; }
}

public class MakePayableRequest : BaseRequest
{
    public List<PayableDebtRequest> Debts { get; set; } = new();
}

public class MakePayableResponse : BaseResponse
{
    public MakePayableResponse(Guid correlationId) : base(correlationId) { }
    public MakePayableResponse() { }
    public List<PayableResult> Debts { get; set; } = new();
}

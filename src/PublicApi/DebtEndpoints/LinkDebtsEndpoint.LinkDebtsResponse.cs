using System;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class LinkDebtsResponse : BaseResponse
{
    public LinkDebtsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public LinkDebtsResponse()
    {
    }

    public string UserId { get; set; } = string.Empty;
    public bool Linked { get; set; }
}

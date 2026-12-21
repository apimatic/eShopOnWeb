using System;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class LinkSpinwheelUserResponse : BaseResponse
{
    public LinkSpinwheelUserResponse(Guid correlationId) : base(correlationId)
    {
    }

    public LinkSpinwheelUserResponse()
    {
    }

    public string UserId { get; set; } = string.Empty;
    public bool Linked { get; set; }
}

using System;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class LinkSpinwheelUserRequest : BaseRequest
{
    /// <summary>The shopper's Spinwheel user ID.</summary>
    public string? UserId { get; set; }

    [JsonIgnore] internal ClaimsPrincipal? User { get; set; }
    [JsonIgnore] internal CancellationToken Aborted { get; set; }
}

public class LinkSpinwheelUserResponse : BaseResponse
{
    public LinkSpinwheelUserResponse(Guid correlationId) : base(correlationId)
    {
    }

    public LinkSpinwheelUserResponse()
    {
    }

    public string UserId { get; set; } = string.Empty;
}

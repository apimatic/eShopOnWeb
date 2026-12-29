using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelper
{
    public const string AUTH_SCHEME = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme;

    /// <summary>Runs the handler and turns a SubscriptionApiException into its HTTP status (same ladder everywhere).</summary>
    public static async Task<ActionResult<T>> Run<T>(ControllerBase endpoint, Func<string, Task<T>> work)
    {
        var userName = endpoint.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName)) return endpoint.Unauthorized();
        try
        {
            return await work(userName);
        }
        catch (SubscriptionApiException ex)
        {
            return endpoint.StatusCode(ex.StatusCode, new { statusCode = ex.StatusCode, message = ex.Message });
        }
    }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId, SubscriptionDto subscription) : base(correlationId)
    {
        Subscription = subscription;
    }

    public SubscriptionDto Subscription { get; set; }
}

public class SubscriptionListResponse : BaseResponse
{
    public SubscriptionListResponse(Guid correlationId) : base(correlationId) { }
    public System.Collections.Generic.IReadOnlyList<SubscriptionDto> Subscriptions { get; set; } = Array.Empty<SubscriptionDto>();
}

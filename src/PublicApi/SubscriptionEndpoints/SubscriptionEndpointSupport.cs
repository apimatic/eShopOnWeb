using System;
using System.Collections.Generic;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    /// <summary>The caller's identity comes from the JWT only (ClaimTypes.Name), never from the body.</summary>
    public static string? UserName(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    public static IResult Failure(HttpContext http, SubscriptionException ex, Guid correlationId)
    {
        if (ex.RetryAfterSeconds is int s)
            http.Response.Headers["Retry-After"] = s.ToString();
        return Results.Json(new
        {
            statusCode = ex.StatusCode,
            message = ex.Message,
            details = ex.Details,
            correlationId,
        }, statusCode: ex.StatusCode);
    }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan list was cut short by the page ceiling.</summary>
    public bool Truncated { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SubscribeResponse : BaseResponse
{
    public SubscribeResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto? Subscription { get; set; }
    /// <summary>False when the subscription already existed (repeat/double-click); still a success.</summary>
    public bool Created { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    public int Count { get; set; }
}

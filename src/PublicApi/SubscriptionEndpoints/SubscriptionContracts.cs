using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public abstract class CallerRequest : BaseRequest
{
    /// <summary>Identity taken from the JWT; never read from the body.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Caller { get; set; }
}

public class SubscribeRequest : CallerRequest
{
    /// <summary>Handle of the plan to subscribe to (one returned by GET /api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchPlanBody
{
    /// <summary>Handle of the plan to move the subscription to.</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : CallerRequest
{
    public string SubscriptionId { get; set; } = "";
    public string? PlanHandle { get; set; }
}

public class CancelSubscriptionRequest : CallerRequest
{
    public string SubscriptionId { get; set; } = "";
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListPlansResponse() { }
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan list may be incomplete (read cut short).</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionDto? Subscription { get; set; }
}

public class ListSubscriptionsResponse : BaseResponse
{
    public ListSubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionsResponse() { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

internal static class EndpointSupport
{
    public static string? CallerName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    /// <summary>Runs a service call and converts a <see cref="SubscriptionException"/> into the same ErrorDetails body the API's middleware uses.</summary>
    public static async Task<IResult> RunAsync(Func<Task<IResult>> call)
    {
        try
        {
            return await call();
        }
        catch (SubscriptionException ex)
        {
            return Results.Json(new ErrorDetails { StatusCode = ex.StatusCode, Message = ex.Message }, statusCode: ex.StatusCode);
        }
    }

    public static IResult Unauthorized() =>
        Results.Json(new ErrorDetails { StatusCode = 401, Message = "Caller identity is missing from the token." }, statusCode: 401);
}

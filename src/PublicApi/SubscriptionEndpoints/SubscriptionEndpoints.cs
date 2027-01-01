using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelpers
{
    public const string Tag = "SubscriptionEndpoints";

    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } n ? n : null;

    public static async Task<IResult> Run(ClaimsPrincipal user, Func<string, Task<IResult>> action)
    {
        var name = UserName(user);
        if (name is null) return Results.Unauthorized();
        try
        {
            return await action(name);
        }
        catch (SubscriptionException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);
        }
    }
}

/// <summary>List subscription plans of the configured product family</summary>
public class SubscriptionPlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, HttpContext http) =>
                await SubscriptionEndpointHelpers.Run(user, async _ =>
                {
                    var listing = await service.ListPlansAsync(http.RequestAborted);
                    var response = new ListSubscriptionPlansResponse(Guid.NewGuid()) { Truncated = listing.Truncated };
                    response.Plans.AddRange(listing.Plans);
                    return Results.Ok(response);
                }))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }
}

/// <summary>Subscribe the caller to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService service) =>
                await SubscriptionEndpointHelpers.Run(user, async name =>
                {
                    var sub = await service.SubscribeAsync(name, request.PlanHandle ?? "");
                    return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
                }))
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }
}

/// <summary>List the caller's subscriptions</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, HttpContext http) =>
                await SubscriptionEndpointHelpers.Run(user, async name =>
                {
                    var subs = await service.ListMineAsync(name, http.RequestAborted);
                    var response = new ListMySubscriptionsResponse(Guid.NewGuid());
                    response.Subscriptions.AddRange(subs);
                    return Results.Ok(response);
                }))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }
}

/// <summary>Move one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService service) =>
                await SubscriptionEndpointHelpers.Run(user, async name =>
                {
                    var sub = await service.SwitchAsync(name, subscriptionId, request.PlanHandle ?? "");
                    return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
                }))
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }
}

/// <summary>Cancel one of the caller's subscriptions</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service) =>
                await SubscriptionEndpointHelpers.Run(user, async name =>
                {
                    var sub = await service.CancelAsync(name, subscriptionId);
                    return Results.Ok(new SubscriptionResponse(Guid.NewGuid()) { Subscription = sub });
                }))
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }
}

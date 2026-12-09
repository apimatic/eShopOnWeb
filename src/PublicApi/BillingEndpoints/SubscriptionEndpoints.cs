using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class Caller
{
    /// <summary>The signed-in shopper, from the JWT (never from the request body or route).</summary>
    public static string Name(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value
        ?? throw new BillingFailure(401, "The token carries no user name.");
}

/// <summary>
/// Subscribes the signed-in shopper to a plan (no card details)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, SubscriptionService subscriptions) =>
            {
                var created = await subscriptions.Subscribe(Caller.Name(user), request.PlanHandle);
                return Results.Created($"api/subscriptions/{created.Id}", created);
            })
            .Produces<SubscriptionDto>(201)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Shows one of the shopper's subscriptions, with whether it is paid
/// </summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService subscriptions) =>
                Results.Ok(await subscriptions.Get(Caller.Name(user), subscriptionId)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Pause, resume, cancel, restart and switch a subscription
/// </summary>
public class SubscriptionActionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string scheme = JwtBearerDefaults.AuthenticationScheme;

        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = scheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService s) =>
                Results.Ok(await s.Pause(Caller.Name(user), subscriptionId)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = scheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService s) =>
                Results.Ok(await s.Resume(Caller.Name(user), subscriptionId)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = scheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService s) =>
                Results.Ok(await s.Cancel(Caller.Name(user), subscriptionId)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = scheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService s) =>
                Results.Ok(await s.Restart(Caller.Name(user), subscriptionId)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = scheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, SubscriptionService s) =>
                Results.Ok(await s.Switch(Caller.Name(user), subscriptionId, request.PlanHandle)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Shows the shopper's metered usage on one day
/// </summary>
public class GetUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, SubscriptionService s) =>
                Results.Ok(await s.Usage(Caller.Name(user), subscriptionId, date)))
            .Produces<UsageResponse>()
            .WithTags("BillingEndpoints");
    }
}

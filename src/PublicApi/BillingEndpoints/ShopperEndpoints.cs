using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.BillingEndpoints.BillingEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>List the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                RunAsync(user, false, async _ => Results.Ok(await billing.ListPlansAsync(ct))))
            .Produces<ListPlansResponse>().WithTags(SHOPPER_TAG);
    }
}

/// <summary>Subscribe the signed-in shopper to a plan (no card details)</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, SubscribeRequest request, BillingService billing, CancellationToken ct) =>
                RunAsync(user, true, async name =>
                {
                    var sub = await billing.SubscribeAsync(name, request.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{sub.SubscriptionId}", sub);
                }))
            .Produces<SubscriptionDto>(201).WithTags(SHOPPER_TAG);
    }
}

/// <summary>Show one of the shopper's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
                RunAsync(user, true, async name => Results.Ok(await billing.GetSubscriptionAsync(name, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags(SHOPPER_TAG);
    }
}

/// <summary>Pause a subscription</summary>
public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
                RunAsync(user, true, async name => Results.Ok(await billing.PauseAsync(name, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags(SHOPPER_TAG);
    }
}

/// <summary>Resume a paused subscription</summary>
public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
                RunAsync(user, true, async name => Results.Ok(await billing.ResumeAsync(name, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags(SHOPPER_TAG);
    }
}

/// <summary>Cancel a subscription</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
                RunAsync(user, true, async name => Results.Ok(await billing.CancelAsync(name, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags(SHOPPER_TAG);
    }
}

/// <summary>Restart a cancelled subscription</summary>
public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
                RunAsync(user, true, async name => Results.Ok(await billing.RestartAsync(name, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags(SHOPPER_TAG);
    }
}

/// <summary>Switch a subscription to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, int subscriptionId, SwitchPlanRequest request, BillingService billing, CancellationToken ct) =>
                RunAsync(user, true, async name => Results.Ok(await billing.SwitchAsync(name, subscriptionId, request.PlanHandle, ct))))
            .Produces<SubscriptionDto>().WithTags(SHOPPER_TAG);
    }
}

/// <summary>Metered usage of a subscription on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, int subscriptionId, string? date, BillingService billing, CancellationToken ct) =>
                RunAsync(user, true, async name => Results.Ok(await billing.UsageAsync(name, subscriptionId, date, ct))))
            .Produces<UsageResponse>().WithTags(SHOPPER_TAG);
    }
}

using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);

/// <summary>Lists the plans offered in the configured product family</summary>
public class SubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (ISubscriptionService svc, CancellationToken ct) => svc.ListPlansAsync(ct))
            .Produces<PagedResult<PlanDto>>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Subscribes the caller to a plan (idempotent)</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (SubscribeRequest request, ClaimsPrincipal user, HttpContext http, ISubscriptionService svc) =>
                SubscriptionEndpointSupport.Run(user, http, name => svc.SubscribeAsync(name, request.PlanHandle ?? "", http.RequestAborted)))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Lists the caller's subscriptions</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (ClaimsPrincipal user, HttpContext http, ISubscriptionService svc) =>
                SubscriptionEndpointSupport.Run(user, http, name => svc.ListMineAsync(name, http.RequestAborted)))
            .Produces<PagedResult<SubscriptionDto>>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Moves one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, HttpContext http, ISubscriptionService svc) =>
                SubscriptionEndpointSupport.Run(user, http, name => svc.SwitchAsync(name, subscriptionId, request.PlanHandle ?? "", http.RequestAborted)))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Cancels one of the caller's subscriptions</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, ClaimsPrincipal user, HttpContext http, ISubscriptionService svc) =>
                SubscriptionEndpointSupport.Run(user, http, name => svc.CancelAsync(name, subscriptionId, http.RequestAborted)))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

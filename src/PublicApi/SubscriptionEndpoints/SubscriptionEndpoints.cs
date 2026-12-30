using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class CallerIdentity
{
    /// <summary>The caller's identity always comes from the validated JWT, never from the request.</summary>
    public static string Require(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new SubscriptionException(401, "Unauthenticated.");
        return name;
    }

    public static string RequirePlan(PlanHandleRequest? body)
    {
        var handle = body?.Resolve();
        if (string.IsNullOrWhiteSpace(handle)) throw new SubscriptionException(400, "planHandle is required.");
        return handle;
    }
}

/// <summary>GET /api/subscription-plans</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ISubscriptionService service, CancellationToken ct) =>
            {
                var response = new ListSubscriptionPlansResponse(Guid.NewGuid());
                var (plans, truncated) = await service.ListPlansAsync(ct);
                response.Plans.AddRange(plans);
                response.Truncated = truncated;
                return Results.Ok(response);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>POST /api/subscriptions</summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (PlanHandleRequest? body, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                var sub = await service.SubscribeAsync(CallerIdentity.Require(user), CallerIdentity.RequirePlan(body), ct);
                return Results.Ok(new SubscriptionResponse(Guid.NewGuid()) { Subscription = sub });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>GET /api/my-subscriptions</summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                var response = new ListSubscriptionsResponse(Guid.NewGuid());
                response.Subscriptions.AddRange(await service.ListMineAsync(CallerIdentity.Require(user), ct));
                return Results.Ok(response);
            })
            .Produces<ListSubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/switch</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, PlanHandleRequest? body, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                var sub = await service.SwitchAsync(CallerIdentity.Require(user), subscriptionId, CallerIdentity.RequirePlan(body), ct);
                return Results.Ok(new SubscriptionResponse(Guid.NewGuid()) { Subscription = sub });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/cancel</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                var sub = await service.CancelAsync(CallerIdentity.Require(user), subscriptionId, ct);
                return Results.Ok(new SubscriptionResponse(Guid.NewGuid()) { Subscription = sub });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

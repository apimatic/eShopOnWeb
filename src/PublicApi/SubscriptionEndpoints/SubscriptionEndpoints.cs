using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.SubscriptionEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>List the plans the subscription catalog offers</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (MaxioSubscriptionService svc, CancellationToken ct) =>
                Execute(async () =>
                {
                    var result = await svc.ListPlansAsync(ct);
                    var response = new ListSubscriptionPlansResponse(new ListSubscriptionPlansRequest().CorrelationId())
                    {
                        Truncated = result.Truncated,
                    };
                    response.Plans.AddRange(result.Plans);
                    return Results.Ok(response);
                }))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags(Tag);
    }

    private class ListSubscriptionPlansRequest : BaseRequest { }
}

/// <summary>Subscribe the caller to a plan (idempotent)</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (SubscribeRequest request, System.Security.Claims.ClaimsPrincipal user, MaxioSubscriptionService svc, CancellationToken ct) =>
                Execute(async () =>
                {
                    if (UserName(user) is not { } name) return Results.Unauthorized();
                    var sub = await svc.SubscribeAsync(name, request.PlanHandle ?? "", ct);
                    return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
                }))
            .Produces<SubscriptionResponse>()
            .WithTags(Tag);
    }
}

/// <summary>List the caller's own subscriptions</summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (System.Security.Claims.ClaimsPrincipal user, MaxioSubscriptionService svc, CancellationToken ct) =>
                Execute(async () =>
                {
                    if (UserName(user) is not { } name) return Results.Unauthorized();
                    var result = await svc.ListMineAsync(name, ct);
                    var response = new ListMySubscriptionsResponse(System.Guid.NewGuid()) { Truncated = result.Truncated };
                    response.Subscriptions.AddRange(result.Subscriptions);
                    return Results.Ok(response);
                }))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags(Tag);
    }
}

/// <summary>Move one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int subscriptionId, SwitchSubscriptionRequest request, System.Security.Claims.ClaimsPrincipal user, MaxioSubscriptionService svc, CancellationToken ct) =>
                Execute(async () =>
                {
                    if (UserName(user) is not { } name) return Results.Unauthorized();
                    var sub = await svc.SwitchAsync(name, subscriptionId, request.PlanHandle ?? "", ct);
                    return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
                }))
            .Produces<SubscriptionResponse>()
            .WithTags(Tag);
    }
}

/// <summary>Cancel one of the caller's subscriptions</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int subscriptionId, System.Security.Claims.ClaimsPrincipal user, MaxioSubscriptionService svc, CancellationToken ct) =>
                Execute(async () =>
                {
                    if (UserName(user) is not { } name) return Results.Unauthorized();
                    var sub = await svc.CancelAsync(name, subscriptionId, ct);
                    return Results.Ok(new SubscriptionResponse(System.Guid.NewGuid()) { Subscription = sub });
                }))
            .Produces<SubscriptionResponse>()
            .WithTags(Tag);
    }
}

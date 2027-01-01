using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, SubscriptionApiHandler handler, ClaimsPrincipal user, CancellationToken ct) =>
            {
                var correlation = System.Guid.NewGuid();
                return await handler.RunAsync(user, correlation, async _ =>
                {
                    var plans = await service.ListPlansAsync(ct);
                    return Results.Ok(new SubscriptionPlansResponse(correlation) { Plans = plans.Plans, Truncated = plans.Truncated });
                });
            })
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Subscribes the caller to a plan (idempotent per caller and plan).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ISubscriptionService service, SubscriptionApiHandler handler, ClaimsPrincipal user) =>
            {
                var correlation = request.CorrelationId();
                return await handler.RunAsync(user, correlation, async caller =>
                {
                    var sub = await service.SubscribeAsync(caller, request.PlanHandle, CancellationToken.None);
                    return Results.Ok(new SubscriptionResponse(correlation) { Subscription = sub });
                });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Lists the caller's own subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, SubscriptionApiHandler handler, ClaimsPrincipal user, CancellationToken ct) =>
            {
                var correlation = System.Guid.NewGuid();
                return await handler.RunAsync(user, correlation, async caller =>
                {
                    var subs = await service.ListMineAsync(caller, ct);
                    return Results.Ok(new MySubscriptionsResponse(correlation) { Subscriptions = subs.Subscriptions, Truncated = subs.Truncated });
                });
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest body, ISubscriptionService service, SubscriptionApiHandler handler, ClaimsPrincipal user) =>
            {
                var correlation = body.CorrelationId();
                return await handler.RunAsync(user, correlation, async caller =>
                {
                    var sub = await service.SwitchPlanAsync(caller, subscriptionId, body.PlanHandle, CancellationToken.None);
                    return Results.Ok(new SubscriptionResponse(correlation) { Subscription = sub });
                });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Cancels one of the caller's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ISubscriptionService service, SubscriptionApiHandler handler, ClaimsPrincipal user) =>
            {
                var correlation = System.Guid.NewGuid();
                return await handler.RunAsync(user, correlation, async caller =>
                {
                    var sub = await service.CancelAsync(caller, subscriptionId, CancellationToken.None);
                    return Results.Ok(new SubscriptionResponse(correlation) { Subscription = sub });
                });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

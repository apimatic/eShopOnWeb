using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the plans the configured Maxio product family offers.</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext, SubscriptionApi>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (HttpContext ctx, SubscriptionApi api) =>
                await HandleAsync(ctx, api))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext ctx, SubscriptionApi api)
    {
        var response = new ListSubscriptionPlansResponse(System.Guid.NewGuid());
        return await api.RunAsync(response.CorrelationId(), ctx.User, async (svc, _) =>
        {
            var plans = await svc.ListPlansAsync(ctx.RequestAborted);
            response.Plans = plans.Plans;
            response.IsComplete = plans.IsComplete;
            return Results.Ok(response);
        }, needsSubscriber: false);
    }
}

/// <summary>Subscribes the caller to a plan (a repeat returns the existing subscription).</summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionApi>
{
    private HttpContext _ctx = default!;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscribeRequest request, HttpContext ctx, SubscriptionApi api) =>
                await new SubscribeEndpoint { _ctx = ctx }.HandleAsync(request, api))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionApi api)
    {
        var response = new SubscriptionResponse(request.CorrelationId());
        return await api.RunAsync(request.CorrelationId(), _ctx.User, async (svc, subscriber) =>
        {
            var result = await svc.SubscribeAsync(subscriber!, request.PlanHandle, _ctx.RequestAborted);
            response.Subscription = result.Subscription;
            response.Created = result.Created;
            return result.Created ? Results.Created("api/my-subscriptions", response) : Results.Ok(response);
        });
    }
}

/// <summary>Lists the caller's own subscriptions.</summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, SubscriptionApi>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (HttpContext ctx, SubscriptionApi api) =>
                await HandleAsync(ctx, api))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext ctx, SubscriptionApi api)
    {
        var response = new ListMySubscriptionsResponse(System.Guid.NewGuid());
        return await api.RunAsync(response.CorrelationId(), ctx.User, async (svc, subscriber) =>
        {
            response.Subscriptions = (await svc.ListSubscriptionsAsync(subscriber!, ctx.RequestAborted)).Subscriptions;
            return Results.Ok(response);
        });
    }
}

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchPlanRequest, SubscriptionApi>
{
    private HttpContext _ctx = default!;
    private int _subscriptionId;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, SwitchPlanRequest request, HttpContext ctx, SubscriptionApi api) =>
                await new SwitchSubscriptionEndpoint { _ctx = ctx, _subscriptionId = subscriptionId }.HandleAsync(request, api))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchPlanRequest request, SubscriptionApi api)
    {
        var response = new SubscriptionResponse(request.CorrelationId());
        return await api.RunAsync(request.CorrelationId(), _ctx.User, async (svc, subscriber) =>
        {
            var result = await svc.SwitchPlanAsync(subscriber!, _subscriptionId, request.PlanHandle, _ctx.RequestAborted);
            response.Subscription = result.Subscription;
            return Results.Ok(response);
        });
    }
}

/// <summary>Cancels one of the caller's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, int, SubscriptionApi>
{
    private HttpContext _ctx = default!;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, HttpContext ctx, SubscriptionApi api) =>
                await new CancelSubscriptionEndpoint { _ctx = ctx }.HandleAsync(subscriptionId, api))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, SubscriptionApi api)
    {
        var response = new SubscriptionResponse(System.Guid.NewGuid());
        return await api.RunAsync(response.CorrelationId(), _ctx.User, async (svc, subscriber) =>
        {
            var result = await svc.CancelAsync(subscriber!, subscriptionId, _ctx.RequestAborted);
            response.Subscription = result.Subscription;
            return Results.Ok(response);
        });
    }
}

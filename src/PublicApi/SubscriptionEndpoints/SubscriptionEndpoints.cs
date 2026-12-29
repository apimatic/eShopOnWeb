using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelpers
{
    public const string Tag = "SubscriptionEndpoints";
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    public static string UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name) ?? string.Empty;
}

/// <summary>Lists the plans (products of the configured Maxio product family) a shopper can subscribe to.</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPlansRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = SubscriptionEndpointHelpers.Scheme)] async (ISubscriptionService service, HttpContext ctx) =>
                await HandleAsync(new SubscriptionPlansRequest(), service, ctx.RequestAborted))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }

    public Task<IResult> HandleAsync(SubscriptionPlansRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, default);

    public async Task<IResult> HandleAsync(SubscriptionPlansRequest request, ISubscriptionService service, System.Threading.CancellationToken ct)
    {
        var plans = await service.ListPlansAsync(ct);
        return Results.Ok(new ListSubscriptionPlansResponse(request.CorrelationId()) { Plans = plans.Plans, Truncated = plans.Truncated });
    }
}

/// <summary>Subscribes the calling user to a plan (idempotent per user and plan).</summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = SubscriptionEndpointHelpers.Scheme)] async (SubscribeRequest request, ISubscriptionService service, HttpContext ctx) =>
            {
                request.UserName = SubscriptionEndpointHelpers.UserName(ctx.User);
                return await HandleAsync(request, service, ctx.RequestAborted);
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, default);

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service, System.Threading.CancellationToken ct)
    {
        var sub = await service.SubscribeAsync(request.UserName, request.PlanHandle, ct);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
    }
}

/// <summary>Lists the calling user's subscriptions.</summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = SubscriptionEndpointHelpers.Scheme)] async (ISubscriptionService service, HttpContext ctx) =>
                await HandleAsync(new MySubscriptionsRequest { UserName = SubscriptionEndpointHelpers.UserName(ctx.User) }, service, ctx.RequestAborted))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }

    public Task<IResult> HandleAsync(MySubscriptionsRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, default);

    public async Task<IResult> HandleAsync(MySubscriptionsRequest request, ISubscriptionService service, System.Threading.CancellationToken ct)
    {
        var list = await service.ListMineAsync(request.UserName, ct);
        return Results.Ok(new ListMySubscriptionsResponse(request.CorrelationId()) { Subscriptions = list.Subscriptions, Truncated = list.Truncated });
    }
}

/// <summary>Moves one of the calling user's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = SubscriptionEndpointHelpers.Scheme)] async (int subscriptionId, SwitchSubscriptionRequest request, ISubscriptionService service, HttpContext ctx) =>
            {
                request.SubscriptionId = subscriptionId;
                request.UserName = SubscriptionEndpointHelpers.UserName(ctx.User);
                return await HandleAsync(request, service, ctx.RequestAborted);
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }

    public Task<IResult> HandleAsync(SwitchSubscriptionRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, default);

    public async Task<IResult> HandleAsync(SwitchSubscriptionRequest request, ISubscriptionService service, System.Threading.CancellationToken ct)
    {
        var sub = await service.SwitchAsync(request.UserName, request.SubscriptionId, request.PlanHandle, ct);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
    }
}

/// <summary>Cancels one of the calling user's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = SubscriptionEndpointHelpers.Scheme)] async (int subscriptionId, ISubscriptionService service, HttpContext ctx) =>
                await HandleAsync(new CancelSubscriptionRequest { SubscriptionId = subscriptionId, UserName = SubscriptionEndpointHelpers.UserName(ctx.User) }, service, ctx.RequestAborted))
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }

    public Task<IResult> HandleAsync(CancelSubscriptionRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, default);

    public async Task<IResult> HandleAsync(CancelSubscriptionRequest request, ISubscriptionService service, System.Threading.CancellationToken ct)
    {
        var sub = await service.CancelAsync(request.UserName, request.SubscriptionId, ct);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
    }
}

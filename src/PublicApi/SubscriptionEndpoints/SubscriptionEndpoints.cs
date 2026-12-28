using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to. Optional; defaults to the standard plan.</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse() { }
    public SubscriptionResponse(System.Guid correlationId) : base(correlationId) { }
    public SubscriptionDto? Subscription { get; set; }
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse() { }
    public ListPlansResponse(System.Guid correlationId) : base(correlationId) { }
    public System.Collections.Generic.IReadOnlyList<PlanDto> Plans { get; set; } = System.Array.Empty<PlanDto>();
    public bool Truncated { get; set; }
}

public class ListSubscriptionsResponse : BaseResponse
{
    public ListSubscriptionsResponse() { }
    public ListSubscriptionsResponse(System.Guid correlationId) : base(correlationId) { }
    public System.Collections.Generic.IReadOnlyList<SubscriptionDto> Subscriptions { get; set; } = System.Array.Empty<SubscriptionDto>();
    public bool Truncated { get; set; }
}

internal static class SubscriptionAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public static string? UserName(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value;
}

/// <summary>Lists the subscription plans on offer.</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = SubscriptionAuth.Scheme)] async (ISubscriptionService svc, CancellationToken ct) =>
                await HandleAsync(svc, ct))
            .Produces<ListPlansResponse>().WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService svc) => HandleAsync(svc, default);

    private async Task<IResult> HandleAsync(ISubscriptionService svc, CancellationToken ct)
    {
        var list = await svc.ListPlansAsync(ct);
        return Results.Ok(new ListPlansResponse(System.Guid.NewGuid()) { Plans = list.Plans, Truncated = list.Truncated });
    }
}

/// <summary>Subscribes the caller to a plan.</summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = SubscriptionAuth.Scheme)] async (SubscribeRequest? request, ISubscriptionService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await HandleAsync(request ?? new SubscribeRequest(), svc, user, ct))
            .Produces<SubscriptionResponse>().WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService svc) => HandleAsync(request, svc, new ClaimsPrincipal(), default);

    private async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService svc, ClaimsPrincipal user, CancellationToken ct)
    {
        var name = SubscriptionAuth.UserName(user);
        if (name is null) return Results.Unauthorized();
        var sub = await svc.SubscribeAsync(name, request.PlanHandle, ct);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
    }
}

/// <summary>Lists the caller's own subscriptions.</summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = SubscriptionAuth.Scheme)] async (ISubscriptionService svc, ClaimsPrincipal user, CancellationToken ct) =>
            {
                var name = SubscriptionAuth.UserName(user);
                if (name is null) return Results.Unauthorized();
                var list = await svc.ListMySubscriptionsAsync(name, ct);
                return Results.Ok(new ListSubscriptionsResponse(System.Guid.NewGuid()) { Subscriptions = list.Subscriptions, Truncated = list.Truncated });
            })
            .Produces<ListSubscriptionsResponse>().WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService svc) => Task.FromResult(Results.Ok());
}

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = SubscriptionAuth.Scheme)] async (int subscriptionId, SwitchSubscriptionRequest request, ISubscriptionService svc, ClaimsPrincipal user, CancellationToken ct) =>
            {
                var name = SubscriptionAuth.UserName(user);
                if (name is null) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(request?.PlanHandle)) return Results.BadRequest(new { message = "planHandle is required." });
                var sub = await svc.SwitchAsync(name, subscriptionId, request.PlanHandle, ct);
                return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
            })
            .Produces<SubscriptionResponse>().WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SwitchSubscriptionRequest request, ISubscriptionService svc) => Task.FromResult(Results.Ok());
}

/// <summary>Cancels one of the caller's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = SubscriptionAuth.Scheme)] async (int subscriptionId, ISubscriptionService svc, ClaimsPrincipal user, CancellationToken ct) =>
            {
                var name = SubscriptionAuth.UserName(user);
                if (name is null) return Results.Unauthorized();
                var sub = await svc.CancelAsync(name, subscriptionId, ct);
                return Results.Ok(new SubscriptionResponse(System.Guid.NewGuid()) { Subscription = sub });
            })
            .Produces<SubscriptionResponse>().WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService svc) => Task.FromResult(Results.Ok());
}

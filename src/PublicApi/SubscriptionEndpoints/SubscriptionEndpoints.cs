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
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class EndpointSupport
{
    public const string Tag = "SubscriptionEndpoints";

    public static async Task<IResult> Run(ClaimsPrincipal user, Func<string, Task<IResult>> action)
    {
        var name = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) return Fail(401, "Unauthenticated.");
        try { return await action(name); }
        catch (SubscriptionException ex) { return Fail(ex.Status, ex.Message); }
    }

    public static IResult Fail(int status, string message) =>
        Results.Json(new { statusCode = status, message }, statusCode: status);
}

/// <summary>Lists the plans offered by the configured product family.</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService svc, CancellationToken ct) => await HandleAsync(svc, ct))
            .Produces<ListPlansResponse>().WithTags(EndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(ISubscriptionService svc, CancellationToken ct)
    {
        try
        {
            var (plans, truncated) = await svc.ListPlansAsync(ct);
            return Results.Ok(new ListPlansResponse(Guid.NewGuid()) { Plans = plans.ToList(), Truncated = truncated });
        }
        catch (SubscriptionException ex) { return EndpointSupport.Fail(ex.Status, ex.Message); }
    }
}

/// <summary>Subscribes the caller to a plan.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService svc, CancellationToken ct) => await HandleAsync(request, user, svc, ct))
            .Produces<SubscriptionResponse>().WithTags(EndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService svc, CancellationToken ct) =>
        EndpointSupport.Run(user, async name =>
            Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = await svc.SubscribeAsync(name, request.PlanHandle, ct) }));
}

/// <summary>Lists the caller's subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ClaimsPrincipal, ISubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService svc, CancellationToken ct) => await HandleAsync(user, svc, ct))
            .Produces<ListSubscriptionsResponse>().WithTags(EndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(ClaimsPrincipal user, ISubscriptionService svc, CancellationToken ct) =>
        EndpointSupport.Run(user, async name =>
            Results.Ok(new ListSubscriptionsResponse(Guid.NewGuid()) { Subscriptions = (await svc.ListMineAsync(name, ct)).ToList() }));
}

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, ISubscriptionService svc, CancellationToken ct) =>
                await HandleAsync(subscriptionId, request, user, svc, ct))
            .Produces<SubscriptionResponse>().WithTags(EndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, ISubscriptionService svc, CancellationToken ct) =>
        EndpointSupport.Run(user, async name =>
            Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = await svc.SwitchAsync(name, subscriptionId, request.PlanHandle, ct) }));
}

/// <summary>Cancels one of the caller's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService svc, CancellationToken ct) =>
                await HandleAsync(subscriptionId, user, svc, ct))
            .Produces<SubscriptionResponse>().WithTags(EndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, ISubscriptionService svc, CancellationToken ct) =>
        EndpointSupport.Run(user, async name =>
            Results.Ok(new SubscriptionResponse(Guid.NewGuid()) { Subscription = await svc.CancelAsync(name, subscriptionId, ct) }));
}

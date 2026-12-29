using System.Linq;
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

/// <summary>List the subscription plans on offer</summary>
public class SubscriptionPlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) => await HandleAsync(service, ct))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService service, CancellationToken ct)
    {
        var response = new ListSubscriptionPlansResponse();
        var list = await service.ListPlansAsync(ct);
        response.Plans = list.Plans.Select(p => new SubscriptionPlanDto
        {
            Handle = p.Handle, Name = p.Name, PriceInCents = p.PriceInCents, Price = p.Price,
            Interval = p.Interval, IntervalUnit = p.IntervalUnit,
        }).ToList();
        response.Complete = list.Complete;
        return Results.Ok(response);
    }
}

/// <summary>Subscribe the caller to a plan</summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService service, SubscriberAccessor accessor, CancellationToken ct)
                => await HandleAsync(request, user, service, accessor, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService service, SubscriberAccessor accessor, CancellationToken ct)
    {
        var subscriber = await accessor.ResolveAsync(user);
        if (subscriber is null) return Results.Unauthorized();
        var s = await service.SubscribeAsync(subscriber, request.PlanHandle, ct);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = SubscriptionMapping.ToDto(s) });
    }
}

/// <summary>List the caller's subscriptions</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, SubscriberAccessor accessor, CancellationToken ct)
                => await HandleAsync(user, service, accessor, ct))
            .Produces<ListSubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, ISubscriptionService service, SubscriberAccessor accessor, CancellationToken ct)
    {
        var subscriber = await accessor.ResolveAsync(user);
        if (subscriber is null) return Results.Unauthorized();
        var list = await service.ListSubscriptionsAsync(subscriber, ct);
        return Results.Ok(new ListSubscriptionsResponse { Subscriptions = list.Select(SubscriptionMapping.ToDto).ToList() });
    }
}

/// <summary>Move one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, ISubscriptionService service, SubscriberAccessor accessor, CancellationToken ct)
                => await HandleAsync(subscriptionId, request, user, service, accessor, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, ISubscriptionService service, SubscriberAccessor accessor, CancellationToken ct)
    {
        var subscriber = await accessor.ResolveAsync(user);
        if (subscriber is null) return Results.Unauthorized();
        var s = await service.SwitchPlanAsync(subscriber, subscriptionId, request.PlanHandle, ct);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = SubscriptionMapping.ToDto(s) });
    }
}

/// <summary>Cancel one of the caller's subscriptions</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service, SubscriberAccessor accessor, CancellationToken ct)
                => await HandleAsync(subscriptionId, user, service, accessor, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, ISubscriptionService service, SubscriberAccessor accessor, CancellationToken ct)
    {
        var subscriber = await accessor.ResolveAsync(user);
        if (subscriber is null) return Results.Unauthorized();
        var s = await service.CancelAsync(subscriber, subscriptionId, ct);
        return Results.Ok(new SubscriptionResponse { Subscription = SubscriptionMapping.ToDto(s) });
    }
}

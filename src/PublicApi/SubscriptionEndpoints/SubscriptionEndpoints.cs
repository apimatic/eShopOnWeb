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

/// <summary>List the subscription plans on offer</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (ISubscriptionService service, CancellationToken ct) => HandleAsync(service, ct))
            .Produces<ListPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService service, CancellationToken ct)
    {
        var response = new ListPlansResponse(System.Guid.NewGuid());
        response.Plans.AddRange(await service.ListPlansAsync(ct));
        return Results.Ok(response);
    }
}

/// <summary>Subscribe the calling user to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
                HandleAsync(request, user, service, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct)
    {
        var response = new SubscriptionResponse(request.CorrelationId())
        {
            Subscription = await service.SubscribeAsync(user, request.PlanHandle, ct)
        };
        return Results.Ok(response);
    }
}

/// <summary>List the calling user's subscriptions</summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) => HandleAsync(user, service, ct))
            .Produces<ListSubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct)
    {
        var response = new ListSubscriptionsResponse(System.Guid.NewGuid());
        response.Subscriptions.AddRange(await service.ListMineAsync(user, ct));
        return Results.Ok(response);
    }
}

/// <summary>Move one of the calling user's subscriptions to another plan</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
                HandleAsync(subscriptionId, request, user, service, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user,
        ISubscriptionService service, CancellationToken ct)
    {
        var response = new SubscriptionResponse(request.CorrelationId())
        {
            Subscription = await service.SwitchAsync(user, subscriptionId, request.PlanHandle, ct)
        };
        return Results.Ok(response);
    }
}

/// <summary>Cancel one of the calling user's subscriptions</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
                HandleAsync(subscriptionId, user, service, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct)
    {
        var response = new SubscriptionResponse(System.Guid.NewGuid())
        {
            Subscription = await service.CancelAsync(user, subscriptionId, ct)
        };
        return Results.Ok(response);
    }
}

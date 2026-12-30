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

/// <summary>List the subscription plans on offer</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, HttpContext http) =>
                await HandleAsync(new SubscriptionRequest { CallerName = SubscriptionEndpointSupport.CallerName(http.User) ?? "" }, service, http.RequestAborted))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service)
        => HandleAsync(request, service, default);

    private Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service, System.Threading.CancellationToken ct)
        => SubscriptionEndpointSupport.Run(async () =>
        {
            var plans = await service.ListPlansAsync(ct);
            return Results.Ok(new ListSubscriptionPlansResponse(request.CorrelationId()) { Plans = plans.Plans, Truncated = plans.Truncated });
        });
}

/// <summary>Subscribe the caller to a plan</summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeBody body, ClaimsPrincipal user, ISubscriptionService service, HttpContext http) =>
            {
                var name = SubscriptionEndpointSupport.CallerName(user);
                if (name is null) return Results.Unauthorized();
                return await Handle(new SubscriptionRequest { CallerName = name, PlanHandle = body.PlanHandle }, service, http.RequestAborted);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service)
        => Handle(request, service, default);

    private static Task<IResult> Handle(SubscriptionRequest request, ISubscriptionService service, System.Threading.CancellationToken ct)
        => SubscriptionEndpointSupport.Run(async () =>
        {
            var sub = await service.SubscribeAsync(request.CallerName, request.PlanHandle ?? "", ct);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        });
}

/// <summary>List the caller's own subscriptions</summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, HttpContext http) =>
            {
                var name = SubscriptionEndpointSupport.CallerName(user);
                if (name is null) return Results.Unauthorized();
                return await Handle(new SubscriptionRequest { CallerName = name }, service, http.RequestAborted);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service)
        => Handle(request, service, default);

    private static Task<IResult> Handle(SubscriptionRequest request, ISubscriptionService service, System.Threading.CancellationToken ct)
        => SubscriptionEndpointSupport.Run(async () =>
        {
            var subs = await service.ListMineAsync(request.CallerName, ct);
            return Results.Ok(new ListMySubscriptionsResponse(request.CorrelationId()) { Subscriptions = subs });
        });
}

/// <summary>Switch one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanBody body, ClaimsPrincipal user, ISubscriptionService service, HttpContext http) =>
            {
                var name = SubscriptionEndpointSupport.CallerName(user);
                if (name is null) return Results.Unauthorized();
                return await Handle(new SubscriptionRequest { CallerName = name, SubscriptionId = subscriptionId, PlanHandle = body.PlanHandle }, service, http.RequestAborted);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service)
        => Handle(request, service, default);

    private static Task<IResult> Handle(SubscriptionRequest request, ISubscriptionService service, System.Threading.CancellationToken ct)
        => SubscriptionEndpointSupport.Run(async () =>
        {
            var sub = await service.SwitchAsync(request.CallerName, request.SubscriptionId, request.PlanHandle ?? "", ct);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        });
}

/// <summary>Cancel one of the caller's subscriptions</summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service, HttpContext http) =>
            {
                var name = SubscriptionEndpointSupport.CallerName(user);
                if (name is null) return Results.Unauthorized();
                return await Handle(new SubscriptionRequest { CallerName = name, SubscriptionId = subscriptionId }, service, http.RequestAborted);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service)
        => Handle(request, service, default);

    private static Task<IResult> Handle(SubscriptionRequest request, ISubscriptionService service, System.Threading.CancellationToken ct)
        => SubscriptionEndpointSupport.Run(async () =>
        {
            var sub = await service.CancelAsync(request.CallerName, request.SubscriptionId, ct);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        });
}

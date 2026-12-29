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

/// <summary>Lists the plans (products of the configured Maxio product family) a shopper can subscribe to.</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, CancellationToken, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) => await HandleAsync(ct, service))
            .Produces<ListPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CancellationToken ct, ISubscriptionService service) =>
        EndpointSupport.RunAsync(async () =>
        {
            var result = await service.ListPlansAsync(ct);
            return Results.Ok(new ListPlansResponse { Plans = result.Plans.ToList(), Truncated = result.Truncated });
        });
}

/// <summary>Subscribes the caller to a plan. Repeating the request returns the same subscription.</summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService service) =>
            {
                request.Caller = EndpointSupport.CallerName(user);
                return await HandleAsync(request, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service)
    {
        if (string.IsNullOrEmpty(request.Caller)) return Task.FromResult(EndpointSupport.Unauthorized());
        return EndpointSupport.RunAsync(async () =>
        {
            // A write: not tied to the HTTP abort token, so a hang-up never cuts it after Maxio may have acted.
            var sub = await service.SubscribeAsync(request.Caller!, request.PlanHandle ?? "", CancellationToken.None);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        });
    }
}

/// <summary>Lists the caller's subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, string, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                var caller = EndpointSupport.CallerName(user);
                if (string.IsNullOrEmpty(caller)) return EndpointSupport.Unauthorized();
                return await HandleAsync(caller, service, ct);
            })
            .Produces<ListSubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(string caller, ISubscriptionService service) => HandleAsync(caller, service, CancellationToken.None);

    private Task<IResult> HandleAsync(string caller, ISubscriptionService service, CancellationToken ct) =>
        EndpointSupport.RunAsync(async () =>
        {
            var subs = await service.ListSubscriptionsAsync(caller, ct);
            return Results.Ok(new ListSubscriptionsResponse { Subscriptions = subs.ToList() });
        });
}

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchPlanRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string subscriptionId, SwitchPlanBody body, ClaimsPrincipal user, ISubscriptionService service) =>
            {
                var request = new SwitchPlanRequest { SubscriptionId = subscriptionId, PlanHandle = body.PlanHandle, Caller = EndpointSupport.CallerName(user) };
                return await HandleAsync(request, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SwitchPlanRequest request, ISubscriptionService service)
    {
        if (string.IsNullOrEmpty(request.Caller)) return Task.FromResult(EndpointSupport.Unauthorized());
        return EndpointSupport.RunAsync(async () =>
        {
            var sub = await service.SwitchPlanAsync(request.Caller!, request.SubscriptionId, request.PlanHandle ?? "", CancellationToken.None);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        });
    }
}

/// <summary>Cancels one of the caller's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string subscriptionId, ClaimsPrincipal user, ISubscriptionService service) =>
            {
                var request = new CancelSubscriptionRequest { SubscriptionId = subscriptionId, Caller = EndpointSupport.CallerName(user) };
                return await HandleAsync(request, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CancelSubscriptionRequest request, ISubscriptionService service)
    {
        if (string.IsNullOrEmpty(request.Caller)) return Task.FromResult(EndpointSupport.Unauthorized());
        return EndpointSupport.RunAsync(async () =>
        {
            var sub = await service.CancelAsync(request.Caller!, request.SubscriptionId, CancellationToken.None);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        });
    }
}

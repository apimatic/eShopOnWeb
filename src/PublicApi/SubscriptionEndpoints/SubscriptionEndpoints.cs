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


/// <summary>Lists the plans offered by the configured Maxio product family</summary>
public class SubscriptionPlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) => await HandleAsync(service, ct))
            .Produces<PlanListResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }


    public async Task<IResult> HandleAsync(ISubscriptionService service, CancellationToken ct)
    {
        try
        {
            var catalog = await service.ListPlansAsync(ct);
            return Results.Ok(new PlanListResponse(Guid.NewGuid())
            {
                Plans = catalog.Plans.ToList(),
                IsComplete = catalog.IsComplete,
            });
        }
        catch (SubscriptionException ex)
        {
            return Results.StatusCode(ex.Status);
        }
    }
}

/// <summary>Subscribes the caller to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ISubscriptionService service, CancellationToken ct, PlanHandleBody? body) =>
                await SubscriptionEndpointSupport.Run(http.User, async name =>
                {
                    var sub = await service.SubscribeAsync(name, body?.Resolve(), ct);
                    return Results.Ok(new SubscriptionResponseDto(Guid.NewGuid()) { Subscription = sub });
                }))
            .Produces<SubscriptionResponseDto>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

}

/// <summary>Lists the caller's subscriptions</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ISubscriptionService service, CancellationToken ct) =>
                await SubscriptionEndpointSupport.Run(http.User, async name =>
                    Results.Ok(new SubscriptionListResponse(Guid.NewGuid())
                    {
                        Subscriptions = (await service.ListMineAsync(name, ct)).ToList(),
                    })))
            .Produces<SubscriptionListResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

}

/// <summary>Moves one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, HttpContext http, ISubscriptionService service, CancellationToken ct, PlanHandleBody? body) =>
                await SubscriptionEndpointSupport.Run(http.User, async name =>
                {
                    var sub = await service.SwitchAsync(name, subscriptionId, body?.Resolve(), ct);
                    return Results.Ok(new SubscriptionResponseDto(Guid.NewGuid()) { Subscription = sub });
                }))
            .Produces<SubscriptionResponseDto>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

}

/// <summary>Cancels one of the caller's subscriptions</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, HttpContext http, ISubscriptionService service, CancellationToken ct) =>
                await SubscriptionEndpointSupport.Run(http.User, async name =>
                {
                    var sub = await service.CancelAsync(name, subscriptionId, ct);
                    return Results.Ok(new SubscriptionResponseDto(Guid.NewGuid()) { Subscription = sub });
                }))
            .Produces<SubscriptionResponseDto>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

}

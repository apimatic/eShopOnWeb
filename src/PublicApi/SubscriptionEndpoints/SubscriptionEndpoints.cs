using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the plans of the configured Maxio product family</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (ISubscriptionService service, System.Security.Claims.ClaimsPrincipal user, HttpContext ctx) =>
                SubscriptionEndpointSupport.Run(async () =>
                {
                    var result = await service.ListPlansAsync(ctx.RequestAborted);
                    return Results.Ok(new ListPlansResponse(result.Plans, result.Truncated));
                }))
            .Produces<ListPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Subscribes the caller to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (SubscribeRequestBody body, ISubscriptionService service, System.Security.Claims.ClaimsPrincipal user, HttpContext ctx) =>
                SubscriptionEndpointSupport.Run(user, async name =>
                    Results.Ok(await service.SubscribeAsync(name, body.PlanHandle ?? string.Empty, ctx.RequestAborted))))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Lists the caller's subscriptions</summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (ISubscriptionService service, System.Security.Claims.ClaimsPrincipal user, HttpContext ctx) =>
                SubscriptionEndpointSupport.Run(user, async name =>
                    Results.Ok(await service.ListMySubscriptionsAsync(name, ctx.RequestAborted))))
            .Produces<System.Collections.Generic.IReadOnlyList<SubscriptionDto>>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Moves one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, SwitchPlanRequestBody body, ISubscriptionService service,
                System.Security.Claims.ClaimsPrincipal user, HttpContext ctx) =>
                SubscriptionEndpointSupport.Run(user, async name =>
                    Results.Ok(await service.SwitchPlanAsync(name, subscriptionId, body.PlanHandle ?? string.Empty, ctx.RequestAborted))))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Cancels one of the caller's subscriptions</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, ISubscriptionService service, System.Security.Claims.ClaimsPrincipal user, HttpContext ctx) =>
                SubscriptionEndpointSupport.Run(user, async name =>
                    Results.Ok(await service.CancelAsync(name, subscriptionId, ctx.RequestAborted))))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

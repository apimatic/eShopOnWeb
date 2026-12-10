using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class PlanHandleRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Subscribes the signed-in shopper to a plan, without card details
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var name = user.RequireUserName();
                var dto = await billing.BoundedAsync(t => billing.SubscribeAsync(name, request.PlanHandle, t), ct);
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// A shopper's own subscription, including whether anything is still owed
/// </summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var name = user.RequireUserName();
                return Results.Ok(await billing.BoundedAsync(t => billing.GetSubscriptionAsync(subscriptionId, name, t), ct));
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Pause, resume, cancel and restart a shopper's own subscription
/// </summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, id, u, t) => b.PauseAsync(id, u, t));
        Map(app, "resume", (b, id, u, t) => b.ResumeAsync(id, u, t));
        Map(app, "cancel", (b, id, u, t) => b.CancelAsync(id, u, t));
        Map(app, "restart", (b, id, u, t) => b.RestartAsync(id, u, t));
    }

    private static void Map(IEndpointRouteBuilder app, string action,
        Func<BillingService, int, string, CancellationToken, Task<SubscriptionDto>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId}}/{action}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var name = user.RequireUserName();
                return Results.Ok(await billing.BoundedAsync(t => run(billing, subscriptionId, name, t), ct));
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Switches a shopper's subscription (cancelled ones included) to another plan
/// </summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var name = user.RequireUserName();
                return Results.Ok(await billing.BoundedAsync(t => billing.SwitchPlanAsync(subscriptionId, name, request.PlanHandle, t), ct));
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Metered usage of a shopper's subscription on one day
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var name = user.RequireUserName();
                return Results.Ok(await billing.BoundedAsync(t => billing.GetUsageAsync(subscriptionId, name, date, t), ct));
            })
            .Produces<UsageResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

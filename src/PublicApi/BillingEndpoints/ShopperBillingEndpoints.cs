using System;
using System.Globalization;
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

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Lists the plans a shopper can subscribe to
/// </summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioBillingService billing, CancellationToken ct) => Results.Ok(await billing.ListPlansAsync(ct)))
            .Produces<PlanListDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Subscribes the signed-in shopper to a plan
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
            {
                var sub = await billing.SubscribeAsync(Auth.UserName(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Shows one of the shopper's subscriptions, including whether anything is still owed
/// </summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.GetSubscriptionAsync(Auth.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Pause, resume, cancel, restart and plan switch of a shopper's subscription
/// </summary>
public class SubscriptionLifecycleEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        MapAction(app, "pause", (b, u, id, ct) => b.PauseAsync(u, id, ct));
        MapAction(app, "resume", (b, u, id, ct) => b.ResumeAsync(u, id, ct));
        MapAction(app, "cancel", (b, u, id, ct) => b.CancelAsync(u, id, ct));
        MapAction(app, "restart", (b, u, id, ct) => b.RestartAsync(u, id, ct));

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SwitchPlanAsync(Auth.UserName(user), subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    private static void MapAction(IEndpointRouteBuilder app, string action,
        Func<MaxioBillingService, string?, int, CancellationToken, Task<SubscriptionDto>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await run(billing, Auth.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Metered usage of a subscription on one day
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
            {
                if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    throw new BillingException(400, "date is required, in the form YYYY-MM-DD.");
                return Results.Ok(await billing.UsageAsync(Auth.UserName(user), subscriptionId, day, ct));
            })
            .Produces<UsageDto>()
            .WithTags("BillingEndpoints");
    }
}

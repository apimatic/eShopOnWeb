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
using static Microsoft.eShopWeb.PublicApi.BillingEndpoints.BillingEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class PlanRequest
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? Plan { get; set; }
    public string? Resolve() => PlanHandle ?? Handle ?? Plan;
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (MaxioBillingService billing, CancellationToken ct) =>
                Guard(async () => Results.Ok(new { plans = await billing.ListPlans(ct) })))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (PlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Guard(async () =>
                {
                    var sub = await billing.Subscribe(UserName(user), request.Resolve(), ct);
                    return Results.Created($"api/subscriptions/{sub.SubscriptionId}", sub);
                }))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (string subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Guard(async () => !int.TryParse(subscriptionId, out var id)
                    ? Refuse(404, "Subscription not found.")
                    : Results.Ok(await billing.GetSubscription(UserName(user), id, ct))))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel, restart, switch and usage of a subscription</summary>
public class SubscriptionLifecycleEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, u, id, ct) => b.Pause(u, id, ct));
        Map(app, "resume", (b, u, id, ct) => b.Resume(u, id, ct));
        Map(app, "cancel", (b, u, id, ct) => b.Cancel(u, id, ct));
        Map(app, "restart", (b, u, id, ct) => b.Restart(u, id, ct));

        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (string subscriptionId, PlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Guard(async () => !int.TryParse(subscriptionId, out var id)
                    ? Refuse(404, "Subscription not found.")
                    : Results.Ok(await billing.Switch(UserName(user), id, request.Resolve(), ct))))
            .WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (string subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Guard(async () =>
                {
                    if (!TryParseDate(date, out var day)) return Refuse(400, "The date query parameter must be a real calendar date in the form YYYY-MM-DD.");
                    if (!int.TryParse(subscriptionId, out var id)) return Refuse(404, "Subscription not found.");
                    return Results.Ok(await billing.Usage(UserName(user), id, day, ct));
                }))
            .WithTags("BillingEndpoints");
    }

    private static void Map(IEndpointRouteBuilder app, string action,
        Func<MaxioBillingService, string?, int, CancellationToken, Task<SubscriptionDto>> run)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/" + action,
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (string subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Guard(async () => !int.TryParse(subscriptionId, out var id)
                    ? Refuse(404, "Subscription not found.")
                    : Results.Ok(await run(billing, UserName(user), id, ct))))
            .WithTags("BillingEndpoints");
    }
}

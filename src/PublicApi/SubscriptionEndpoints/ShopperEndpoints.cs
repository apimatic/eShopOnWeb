using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class Caller
{
    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string Name(HttpContext context) =>
        context.User.FindFirst(ClaimTypes.Name)?.Value is { Length: > 0 } name
            ? name
            : throw new BillingException(401, "The token carries no user name.");
}

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

/// <summary>
/// Lists the plans a shopper can subscribe to
/// </summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioBilling billing, CancellationToken ct) => Results.Ok(await billing.ListPlans(ct)))
            .Produces<PlanListDto>()
            .WithTags("SubscriptionEndpoints");
    }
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
            (SubscribeRequest request, HttpContext context, MaxioBilling billing, CancellationToken ct) =>
            {
                var sub = await billing.Subscribe(Caller.Name(context), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Shows one of the caller's subscriptions, with whether anything is owed on it
/// </summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, HttpContext context, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.GetSubscription(Caller.Name(context), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Pause, resume, cancel and restart one of the caller's subscriptions
/// </summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var scheme = JwtBearerDefaults.AuthenticationScheme;
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, HttpContext context, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.Pause(Caller.Name(context), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, HttpContext context, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.Resume(Caller.Name(context), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, HttpContext context, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.Cancel(Caller.Name(context), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, HttpContext context, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.Restart(Caller.Name(context), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Switches one of the caller's subscriptions to another plan
/// </summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, HttpContext context, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.Switch(Caller.Name(context), subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Shows the metered usage of one of the caller's subscriptions on a single day
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, HttpContext context, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.UsageForDay(Caller.Name(context), subscriptionId, date, ct)))
            .Produces<UsageDayDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

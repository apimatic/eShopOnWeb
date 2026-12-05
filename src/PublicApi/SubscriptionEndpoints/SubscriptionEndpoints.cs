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

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    public DateOnly? Date { get; set; }
}

internal static class Caller
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity, from the JWT.</summary>
    public static string Name(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name
        ?? throw new BillingException(401, "The token carries no user name.");
}

/// <summary>
/// A signed-in shopper subscribes to a plan
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async
            (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var sub = await billing.SubscribeAsync(Caller.Name(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.SubscriptionId}", new SubscriptionResponseDto(request.CorrelationId(), sub));
            })
            .Produces<SubscriptionResponseDto>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// A shopper sees one of their subscriptions
/// </summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var sub = await billing.GetSubscriptionAsync(Caller.Name(user), subscriptionId, ct);
                return Results.Ok(new SubscriptionResponseDto(Guid.NewGuid(), sub));
            })
            .Produces<SubscriptionResponseDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Pause, resume, cancel and restart a subscription
/// </summary>
public class SubscriptionStatusEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, c, id, ct) => b.PauseAsync(c, id, ct));
        Map(app, "resume", (b, c, id, ct) => b.ResumeAsync(c, id, ct));
        Map(app, "cancel", (b, c, id, ct) => b.CancelAsync(c, id, ct));
        Map(app, "restart", (b, c, id, ct) => b.RestartAsync(c, id, ct));
    }

    private static void Map(IEndpointRouteBuilder app, string action,
        Func<BillingService, string, int, CancellationToken, Task<SubscriptionDto>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId}}/{action}",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var sub = await run(billing, Caller.Name(user), subscriptionId, ct);
                return Results.Ok(new SubscriptionResponseDto(Guid.NewGuid(), sub));
            })
            .Produces<SubscriptionResponseDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Switch a subscription to another plan
/// </summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var sub = await billing.SwitchAsync(Caller.Name(user), subscriptionId, request.PlanHandle, ct);
                return Results.Ok(new SubscriptionResponseDto(request.CorrelationId(), sub));
            })
            .Produces<SubscriptionResponseDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// A shopper sees their metered usage on one day
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var usage = await billing.GetUsageAsync(Caller.Name(user), subscriptionId, date, Guid.NewGuid(), ct);
                return Results.Ok(usage);
            })
            .Produces<UsageResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Staff set the date a subscriber is next billed
/// </summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Caller.Jwt)] async
            (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
            {
                var sub = await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct);
                return Results.Ok(new SubscriptionResponseDto(request.CorrelationId(), sub));
            })
            .Produces<SubscriptionResponseDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

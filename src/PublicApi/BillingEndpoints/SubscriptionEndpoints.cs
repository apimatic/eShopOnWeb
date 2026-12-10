using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class PlanHandleRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SubscriptionDtoResponse : BaseResponse
{
    public SubscriptionDtoResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto? Subscription { get; set; }
}

public class DayUsageResponse : BaseResponse
{
    public DayUsageResponse(Guid correlationId) : base(correlationId) { }
    public DayUsageDto? Usage { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    public string? Date { get; set; }
}

public class NextBillingDateResponse : BaseResponse
{
    public NextBillingDateResponse(Guid correlationId) : base(correlationId) { }
    public NextBillingDateDto? NextBilling { get; set; }
}

internal static class Caller
{
    /// <summary>The shopper's identity comes from the JWT's name claim.</summary>
    public static string Name(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name) ?? throw new BillingException(401, "The token carries no user name.");
}

/// <summary>
/// A signed-in shopper subscribes to a plan, without card details
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (PlanHandleRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var sub = await billing.SubscribeAsync(Caller.Name(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", new SubscriptionDtoResponse(request.CorrelationId()) { Subscription = sub });
            })
            .Produces<SubscriptionDtoResponse>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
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
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(new SubscriptionDtoResponse(Guid.NewGuid()) { Subscription = await billing.GetSubscriptionAsync(Caller.Name(user), subscriptionId, ct) }))
            .Produces<SubscriptionDtoResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Pause, resume, cancel and restart a subscription
/// </summary>
public class SubscriptionActionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, u, id, ct) => b.PauseAsync(u, id, ct));
        Map(app, "resume", (b, u, id, ct) => b.ResumeAsync(u, id, ct));
        Map(app, "cancel", (b, u, id, ct) => b.CancelAsync(u, id, ct));
        Map(app, "restart", (b, u, id, ct) => b.RestartAsync(u, id, ct));
    }

    private static void Map(IEndpointRouteBuilder app, string action, Func<BillingService, string, int, CancellationToken, Task<SubscriptionDto>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId}}/{action}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(new SubscriptionDtoResponse(Guid.NewGuid()) { Subscription = await run(billing, Caller.Name(user), subscriptionId, ct) }))
            .Produces<SubscriptionDtoResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// A shopper switches a subscription to another plan
/// </summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(new SubscriptionDtoResponse(request.CorrelationId()) { Subscription = await billing.SwitchAsync(Caller.Name(user), subscriptionId, request.PlanHandle, ct) }))
            .Produces<SubscriptionDtoResponse>()
            .WithTags("BillingEndpoints");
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
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(new DayUsageResponse(Guid.NewGuid()) { Usage = await billing.GetUsageAsync(Caller.Name(user), subscriptionId, date, ct) }))
            .Produces<DayUsageResponse>()
            .WithTags("BillingEndpoints");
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
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(new NextBillingDateResponse(request.CorrelationId()) { NextBilling = await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct) }))
            .Produces<NextBillingDateResponse>()
            .WithTags("BillingEndpoints");
    }
}

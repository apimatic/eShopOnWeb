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

internal static class BillingCaller
{
    /// <summary>The caller's identity comes from the JWT (its name claim).</summary>
    public static string Name(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name ? name : throw new BillingException(401, "The token carries no user name.");
}

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>
/// A signed-in shopper subscribes to a plan (no card details)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(request, user, billing, ct))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle)) throw new BillingException(400, "The plan handle is required.");
        var subscription = await billing.SubscribeAsync(BillingCaller.Name(user), request.PlanHandle, ct);
        return Results.Created($"api/subscriptions/{subscription.SubscriptionId}", subscription);
    }
}

/// <summary>
/// A shopper sees one of their subscriptions
/// </summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, user, billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct)
    {
        return Results.Ok(await billing.GetAsync(BillingCaller.Name(user), subscriptionId, ct));
    }
}

/// <summary>
/// A shopper pauses a subscription
/// </summary>
public class SubscriptionPauseEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, user, billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct)
    {
        return Results.Ok(await billing.PauseAsync(BillingCaller.Name(user), subscriptionId, ct));
    }
}

/// <summary>
/// A shopper resumes a paused subscription
/// </summary>
public class SubscriptionResumeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, user, billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct)
    {
        return Results.Ok(await billing.ResumeAsync(BillingCaller.Name(user), subscriptionId, ct));
    }
}

/// <summary>
/// A shopper cancels a subscription
/// </summary>
public class SubscriptionCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, user, billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct)
    {
        return Results.Ok(await billing.CancelAsync(BillingCaller.Name(user), subscriptionId, ct));
    }
}

/// <summary>
/// A shopper restarts a cancelled subscription
/// </summary>
public class SubscriptionRestartEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, user, billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct)
    {
        return Results.Ok(await billing.RestartAsync(BillingCaller.Name(user), subscriptionId, ct));
    }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>
/// A shopper switches a subscription (cancelled ones included) to another plan
/// </summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, request, user, billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle)) throw new BillingException(400, "The plan handle is required.");
        return Results.Ok(await billing.SwitchAsync(BillingCaller.Name(user), subscriptionId, request.PlanHandle, ct));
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
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, date, user, billing, ct))
            .Produces<UsageDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "The date query parameter is required, as YYYY-MM-DD.");
        return Results.Ok(await billing.UsageAsync(BillingCaller.Name(user), subscriptionId, day, ct));
    }
}

public class NextBillingDateRequest : BaseRequest
{
    public string? Date { get; set; }
}

/// <summary>
/// Staff set the date a subscriber is next billed
/// </summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, request, billing, ct))
            .Produces<NextBillingDateDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "The date is required, as YYYY-MM-DD.");
        return Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, day, ct));
    }
}

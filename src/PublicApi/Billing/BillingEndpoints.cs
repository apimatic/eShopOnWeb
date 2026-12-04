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

namespace Microsoft.eShopWeb.PublicApi.Billing;

// Shopper endpoints take the caller's identity from the JWT; staff endpoints require the administrator role.

internal static class BillingAuth
{
    public const string ADMIN_ROLE = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name
        ?? throw new BillingException(401, "The token does not identify a user.");
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)] async
            (MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlans(Guid.NewGuid(), ct)))
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan (no card details)</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)] async
            (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
            {
                var sub = await billing.Subscribe(BillingAuth.UserName(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.SubscriptionId}", new SubscriptionDetailResponse(request.CorrelationId(), sub));
            })
            .Produces<SubscriptionDetailResponse>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions, including whether it is paid</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(new SubscriptionDetailResponse(Guid.NewGuid(), await billing.GetSubscription(BillingAuth.UserName(user), subscriptionId, ct))))
            .Produces<SubscriptionDetailResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pauses a subscription</summary>
public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(new SubscriptionDetailResponse(Guid.NewGuid(), await billing.Pause(BillingAuth.UserName(user), subscriptionId, ct))))
            .Produces<SubscriptionDetailResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Resumes a paused subscription</summary>
public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(new SubscriptionDetailResponse(Guid.NewGuid(), await billing.Resume(BillingAuth.UserName(user), subscriptionId, ct))))
            .Produces<SubscriptionDetailResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Cancels a subscription</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(new SubscriptionDetailResponse(Guid.NewGuid(), await billing.Cancel(BillingAuth.UserName(user), subscriptionId, ct))))
            .Produces<SubscriptionDetailResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Restarts a canceled subscription</summary>
public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(new SubscriptionDetailResponse(Guid.NewGuid(), await billing.Restart(BillingAuth.UserName(user), subscriptionId, ct))))
            .Produces<SubscriptionDetailResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Switches a subscription to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(new SubscriptionDetailResponse(request.CorrelationId(),
                    await billing.Switch(BillingAuth.UserName(user), subscriptionId, request.PlanHandle, ct))))
            .Produces<SubscriptionDetailResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows the metered usage of a subscription for one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingAuth.SCHEME)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.UsageForDay(BillingAuth.UserName(user), subscriptionId, date, Guid.NewGuid(), ct)))
            .Produces<DailyUsageResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: adds a plan with a name, monthly price and brand</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingAuth.ADMIN_ROLE, AuthenticationSchemes = BillingAuth.SCHEME)] async
            (CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlan(request, ct);
                return Results.Created($"api/plans", new PlanResponse(request.CorrelationId(), plan));
            })
            .Produces<PlanResponse>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: prices a plan in another currency</summary>
public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingAuth.ADMIN_ROLE, AuthenticationSchemes = BillingAuth.SCHEME)] async
            (int planId, CreateCurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(new PlanResponse(request.CorrelationId(), await billing.AddCurrencyPrice(planId, request.Currency, request.Price, ct))))
            .Produces<PlanResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: sets the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingAuth.ADMIN_ROLE, AuthenticationSchemes = BillingAuth.SCHEME)] async
            (int subscriptionId, SetNextBillingDateRequest request, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, request.CorrelationId(), ct)))
            .Produces<NextBillingDateResponse>()
            .WithTags("BillingEndpoints");
    }
}

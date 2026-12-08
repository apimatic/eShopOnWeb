using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

// Caller identity and role come from the JWT. Failures are BillingException, which ExceptionMiddleware turns
// into a 4xx/5xx with a reason.

internal static class BillingAuth
{
    public const string SHOPPER_SCHEME = JwtBearerDefaults.AuthenticationScheme;

    public static string Identity(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name ? name : throw new BillingException(401, "The token carries no user name.");
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlans(ct)))
            .Produces<System.Collections.Generic.List<PlanDto>>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan (no card details).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (SubscribeRequestBody request, BillingService billing, ClaimsPrincipal user, CancellationToken ct) =>
            {
                var sub = await billing.Subscribe(BillingAuth.Identity(user), request, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            })
            .Produces<SubscriptionDto>(201)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>One subscription of the caller, with whether anything is owed.</summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (int subscriptionId, BillingService billing, ClaimsPrincipal user, CancellationToken ct) =>
                Results.Ok(await billing.GetSubscription(BillingAuth.Identity(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionPauseEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (int subscriptionId, BillingService billing, ClaimsPrincipal user, CancellationToken ct) =>
                Results.Ok(await billing.Pause(BillingAuth.Identity(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionResumeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (int subscriptionId, BillingService billing, ClaimsPrincipal user, CancellationToken ct) =>
                Results.Ok(await billing.Resume(BillingAuth.Identity(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (int subscriptionId, BillingService billing, ClaimsPrincipal user, CancellationToken ct) =>
                Results.Ok(await billing.Cancel(BillingAuth.Identity(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionRestartEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (int subscriptionId, BillingService billing, ClaimsPrincipal user, CancellationToken ct) =>
                Results.Ok(await billing.Restart(BillingAuth.Identity(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (int subscriptionId, SwitchRequestBody request, BillingService billing, ClaimsPrincipal user, CancellationToken ct) =>
                Results.Ok(await billing.Switch(BillingAuth.Identity(user), subscriptionId, request, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (int subscriptionId, string? date, BillingService billing, ClaimsPrincipal user, CancellationToken ct) =>
                Results.Ok(await billing.Usage(BillingAuth.Identity(user), subscriptionId, date, ct)))
            .Produces<UsageDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: add a plan (name, monthly price, catalog brand).</summary>
public class PlanCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (CreatePlanRequestBody request, BillingService billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlan(request, ct);
                return Results.Created($"api/plans", plan);
            })
            .Produces<PlanDto>(201)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: price a plan in another currency.</summary>
public class PlanCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (int planId, CurrencyPriceRequestBody request, BillingService billing, CancellationToken ct) =>
                Results.Created($"api/admin/plans/{planId}/currency-prices", await billing.CreateCurrencyPrice(planId, request, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: set the date a subscriber is next billed.</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingAuth.SHOPPER_SCHEME)] async (int subscriptionId, NextBillingDateRequestBody request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDate(subscriptionId, request, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

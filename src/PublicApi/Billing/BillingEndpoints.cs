using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal static class BillingAuth
{
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name
        ?? throw new BillingException(401, "The token carries no user name.");
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (BillingService billing, HttpContext http) =>
                    Results.Ok(await billing.ListPlans(http.RequestAborted)))
            .Produces<PlanListResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user,
                    BillingService billing, HttpContext http) =>
                {
                    var sub = await billing.Subscribe(BillingAuth.UserName(user), request.PlanHandle, http.RequestAborted);
                    return Results.Created($"api/subscriptions/{sub.Id}", sub);
                })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions.</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user,
                    BillingService billing, HttpContext http) =>
                    Results.Ok(await billing.GetSubscription(subscriptionId, BillingAuth.UserName(user), http.RequestAborted)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel and restart a subscription.</summary>
public class SubscriptionStatusEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user,
                    BillingService billing, HttpContext http) =>
                    Results.Ok(await billing.Pause(subscriptionId, BillingAuth.UserName(user), http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user,
                    BillingService billing, HttpContext http) =>
                    Results.Ok(await billing.Resume(subscriptionId, BillingAuth.UserName(user), http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user,
                    BillingService billing, HttpContext http) =>
                    Results.Ok(await billing.Cancel(subscriptionId, BillingAuth.UserName(user), http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user,
                    BillingService billing, HttpContext http) =>
                    Results.Ok(await billing.Restart(subscriptionId, BillingAuth.UserName(user), http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Switches a subscription to another plan.</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, SwitchPlanRequest request,
                    ClaimsPrincipal user, BillingService billing, HttpContext http) =>
                    Results.Ok(await billing.Switch(subscriptionId, BillingAuth.UserName(user), request.PlanHandle, http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage of a subscription on one day.</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, string? date,
                    ClaimsPrincipal user, BillingService billing, HttpContext http) =>
                    Results.Ok(await billing.UsageForDay(subscriptionId, BillingAuth.UserName(user), date, http.RequestAborted)))
            .Produces<UsageDayResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: add a plan.</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Scheme)] async (CreatePlanRequest request,
                    BillingService billing, HttpContext http) =>
                {
                    var plan = await billing.CreatePlan(request, http.RequestAborted);
                    return Results.Created($"api/admin/plans/{plan.Id}", plan);
                })
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: price a plan in another currency.</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
                [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Scheme)] async (int planId,
                    CurrencyPriceRequest request, BillingService billing, HttpContext http) =>
                    Results.Ok(await billing.AddCurrencyPrice(planId, request, http.RequestAborted)))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: set the date a subscriber is next billed.</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
                [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId,
                    NextBillingDateRequest request, BillingService billing, HttpContext http) =>
                    Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, http.RequestAborted)))
            .Produces<NextBillingDateResponse>().WithTags("BillingEndpoints");
    }
}

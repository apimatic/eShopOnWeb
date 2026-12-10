using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal static class BillingAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string Name(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } n ? n
        : throw new BillingException(401, "The token carries no user name.");
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async
            (BillingService billing, IRepository<CatalogBrand> brands, CancellationToken ct) =>
                Results.Ok(await billing.ListPlans(await brands.ListAsync(ct), ct)))
            .Produces<ListPlansResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.Subscribe(BillingAuth.Name(user), request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.Get(BillingAuth.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel and restart a subscription</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Pause(BillingAuth.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Resume(BillingAuth.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Cancel(BillingAuth.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Restart(BillingAuth.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Switches a subscription to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Switch(BillingAuth.Name(user), subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage of a subscription on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Usage(BillingAuth.Name(user), subscriptionId, date, ct)))
            .Produces<UsageResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: adds a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Scheme)] async
            (CreatePlanRequest request, BillingService b, IRepository<CatalogBrand> brands, CancellationToken ct) =>
            {
                var (plan, created) = await b.CreatePlan(request, await brands.ListAsync(ct), ct);
                return created ? Results.Created($"api/plans#{plan.Handle}", plan) : Results.Ok(plan);
            })
            .Produces<PlanDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: prices a plan in another currency</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Scheme)] async
            (int planId, CurrencyPriceRequest request, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.SetCurrencyPrice(planId, request, ct)))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: sets the date a subscriber is next billed</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Scheme)] async
            (int subscriptionId, NextBillingDateRequest request, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

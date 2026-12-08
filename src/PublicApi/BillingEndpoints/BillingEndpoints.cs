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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class BillingAuth
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string Me(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token carries no user name.");
        return name;
    }
}

/// <summary>List the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.Jwt)] async
            (BillingService billing, IReadRepository<CatalogBrand> brands, CancellationToken ct) =>
                Results.Ok(await billing.ListPlans(await brands.ListAsync(ct), ct)))
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribe the caller to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingAuth.Jwt)] async
            (PlanHandleRequest request, ClaimsPrincipal user, BillingService billing, IReadRepository<CatalogBrand> brands, CancellationToken ct) =>
            {
                var sub = await billing.Subscribe(BillingAuth.Me(user), request.PlanHandle, await brands.ListAsync(ct), ct);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Show one of the caller's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingAuth.Jwt)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.GetSubscription(BillingAuth.Me(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel and restart one of the caller's subscriptions</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, me, id, ct) => b.Pause(me, id, ct));
        Map(app, "resume", (b, me, id, ct) => b.Resume(me, id, ct));
        Map(app, "cancel", (b, me, id, ct) => b.Cancel(me, id, ct));
        Map(app, "restart", (b, me, id, ct) => b.Restart(me, id, ct));
    }

    private static void Map(IEndpointRouteBuilder app, string action, Func<BillingService, string, int, CancellationToken, Task<SubscriptionDto>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
            [Authorize(AuthenticationSchemes = BillingAuth.Jwt)] async
            (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await run(billing, BillingAuth.Me(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Switch one of the caller's subscriptions to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingAuth.Jwt)] async
            (int subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, BillingService billing, IReadRepository<CatalogBrand> brands, CancellationToken ct) =>
                Results.Ok(await billing.Switch(BillingAuth.Me(user), subscriptionId, request.PlanHandle, await brands.ListAsync(ct), ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage of one of the caller's subscriptions on a single day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingAuth.Jwt)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    throw new BillingException(400, "date is required and must be formatted yyyy-MM-dd.");
                return Results.Ok(await billing.Usage(BillingAuth.Me(user), subscriptionId, day, ct));
            })
            .Produces<UsageResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: add a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Jwt)] async
            (CreatePlanRequest request, BillingService billing, IReadRepository<CatalogBrand> brands, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlan(request.Name, request.MonthlyPrice, request.BrandId, await brands.ListAsync(ct), ct);
                return Results.Created($"api/plans", plan);
            })
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: price a plan in another currency</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Jwt)] async
            (int planId, CurrencyPriceRequest request, BillingService billing, IReadRepository<CatalogBrand> brands, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPrice(planId, request.Currency, request.Price, await brands.ListAsync(ct), ct)))
            .Produces<CurrencyPriceResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: set the date a subscriber is next billed</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Jwt)] async
            (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

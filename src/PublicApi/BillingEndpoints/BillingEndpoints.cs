using System;
using System.Linq;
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

internal static class BillingHttp
{
    public const string SHOPPER_TAG = "BillingEndpoints";
    public const string ADMIN_ROLES = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller is the Identity user name carried in the JWT.</summary>
    public static string? Caller(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    public static async Task<IResult> Handle(Func<Task<IResult>> work)
    {
        try
        {
            return await work();
        }
        catch (BillingException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: ex.Status);
        }
    }

    public static IResult Unauthenticated() => Results.Problem(detail: "The token carries no user name.", statusCode: 401);
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (MaxioBillingService billing, CancellationToken ct) =>
                BillingHttp.Handle(async () => Results.Ok(await billing.ListPlans(ct))))
            .Produces<PlanListResponse>()
            .WithTags(BillingHttp.SHOPPER_TAG);
    }
}

/// <summary>Subscribes the caller to a plan (no card details)</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing) =>
                BillingHttp.Handle(async () =>
                {
                    var caller = BillingHttp.Caller(user);
                    if (caller == null) return BillingHttp.Unauthenticated();
                    var sub = await billing.Subscribe(caller, request.PlanHandle, CancellationToken.None);
                    return Results.Created($"api/subscriptions/{sub.Id}", sub);
                }))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags(BillingHttp.SHOPPER_TAG);
    }
}

/// <summary>Shows one of the caller's subscriptions</summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingHttp.Handle(async () =>
                {
                    var caller = BillingHttp.Caller(user);
                    if (caller == null) return BillingHttp.Unauthenticated();
                    return Results.Ok(await billing.GetSubscription(caller, subscriptionId, ct));
                }))
            .Produces<SubscriptionDto>()
            .WithTags(BillingHttp.SHOPPER_TAG);
    }
}

/// <summary>Pause, resume, cancel and restart one of the caller's subscriptions</summary>
public class SubscriptionStatusEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, c, id, ct) => b.Pause(c, id, ct));
        Map(app, "resume", (b, c, id, ct) => b.Resume(c, id, ct));
        Map(app, "cancel", (b, c, id, ct) => b.Cancel(c, id, ct));
        Map(app, "restart", (b, c, id, ct) => b.Restart(c, id, ct));
    }

    private static void Map(IEndpointRouteBuilder app, string action, Func<MaxioBillingService, string, int, CancellationToken, Task<SubscriptionDto>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing) =>
                BillingHttp.Handle(async () =>
                {
                    var caller = BillingHttp.Caller(user);
                    if (caller == null) return BillingHttp.Unauthenticated();
                    // a write runs on its own budget, so a hang-up does not cut it after Maxio may have acted
                    return Results.Ok(await run(billing, caller, subscriptionId, CancellationToken.None));
                }))
            .Produces<SubscriptionDto>()
            .WithTags(BillingHttp.SHOPPER_TAG);
    }
}

/// <summary>Switches one of the caller's subscriptions to another plan</summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService billing) =>
                BillingHttp.Handle(async () =>
                {
                    var caller = BillingHttp.Caller(user);
                    if (caller == null) return BillingHttp.Unauthenticated();
                    return Results.Ok(await billing.Switch(caller, subscriptionId, request.PlanHandle, CancellationToken.None));
                }))
            .Produces<SubscriptionDto>()
            .WithTags(BillingHttp.SHOPPER_TAG);
    }
}

/// <summary>Metered usage of one of the caller's subscriptions on a single day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                BillingHttp.Handle(async () =>
                {
                    var caller = BillingHttp.Caller(user);
                    if (caller == null) return BillingHttp.Unauthenticated();
                    return Results.Ok(await billing.GetUsage(caller, subscriptionId, date, ct));
                }))
            .Produces<UsageDayResponse>()
            .WithTags(BillingHttp.SHOPPER_TAG);
    }
}

/// <summary>Staff: adds a plan for one of the shop's brands</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingHttp.ADMIN_ROLES, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (CreatePlanRequest request, IReadRepository<CatalogBrand> brands, MaxioBillingService billing) =>
                BillingHttp.Handle(async () =>
                {
                    if (string.IsNullOrWhiteSpace(request.Name))
                        return Results.Problem(detail: "name is required.", statusCode: 400);
                    if (request.MonthlyPrice is null)
                        return Results.Problem(detail: "monthlyPrice is required.", statusCode: 400);
                    if (string.IsNullOrWhiteSpace(request.Brand))
                        return Results.Problem(detail: "brand is required.", statusCode: 400);

                    var all = await brands.ListAsync();
                    var brand = all.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (brand == null)
                        return Results.Problem(
                            detail: $"Unknown brand '{request.Brand}'. Brands in the catalog: {string.Join(", ", all.Select(b => b.Brand))}.",
                            statusCode: 422);

                    var plan = await billing.CreatePlan(request.Name.Trim(), request.MonthlyPrice.Value, brand.Id, brand.Brand, CancellationToken.None);
                    return Results.Created($"api/plans/{plan.Handle}", plan);
                }))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags(BillingHttp.SHOPPER_TAG);
    }
}

/// <summary>Staff: prices a plan in another currency</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingHttp.ADMIN_ROLES, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int planId, CurrencyPriceRequest request, MaxioBillingService billing) =>
                BillingHttp.Handle(async () =>
                {
                    if (string.IsNullOrWhiteSpace(request.Currency) || request.Currency.Trim().Length != 3)
                        return Results.Problem(detail: "currency must be a three-letter ISO code.", statusCode: 400);
                    if (request.Price is null or <= 0)
                        return Results.Problem(detail: "price must be positive.", statusCode: 400);
                    return Results.Ok(await billing.SetCurrencyPrice(planId, request.Currency, request.Price.Value, CancellationToken.None));
                }))
            .Produces<CurrencyPriceDto>()
            .WithTags(BillingHttp.SHOPPER_TAG);
    }
}

/// <summary>Staff: sets the date a subscriber is next billed</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingHttp.ADMIN_ROLES, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing) =>
                BillingHttp.Handle(async () =>
                    Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, CancellationToken.None))))
            .Produces<SubscriptionDto>()
            .WithTags(BillingHttp.SHOPPER_TAG);
    }
}

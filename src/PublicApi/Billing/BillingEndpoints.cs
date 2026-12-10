using System;
using System.Collections.Generic;
using System.Globalization;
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

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal static class BillingEndpointHelpers
{
    public const string Shopper = "Shopper";

    /// <summary>The caller's identity comes only from the JWT (ClaimTypes.Name).</summary>
    public static string? User(ClaimsPrincipal principal) => principal.FindFirst(ClaimTypes.Name)?.Value;

    public static async Task<IReadOnlyDictionary<int, string>> Brands(IRepository<CatalogBrand> repo) =>
        (await repo.ListAsync()).ToDictionary(b => b.Id, b => b.Brand);

    public static IResult Reason(int status, string reason) => Results.Json(new { reason }, statusCode: status);

    public static IResult Unauthenticated() => Reason(401, "A signed-in user is required");

    public static async Task<IResult> Guard(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (BillingException ex) { return Reason(ex.StatusCode, ex.Message); }
    }
}

public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (IRepository<CatalogBrand> brands, BillingService billing, HttpContext http) =>
                await HandleAsync(brands, billing, http.RequestAborted))
            .Produces<PlanListResponse>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(IRepository<CatalogBrand> brands, BillingService billing, CancellationToken ct) =>
        BillingEndpointHelpers.Guard(async () =>
            Results.Ok(await billing.GetPlans(await BillingEndpointHelpers.Brands(brands), ct)));
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, IRepository<CatalogBrand> brands, BillingService billing, HttpContext http) =>
                await HandleAsync(request, brands, billing, http.User, http.RequestAborted))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, IRepository<CatalogBrand> brands, BillingService billing, ClaimsPrincipal user, CancellationToken ct) =>
        BillingEndpointHelpers.Guard(async () =>
        {
            var me = BillingEndpointHelpers.User(user);
            if (me == null) return BillingEndpointHelpers.Unauthenticated();
            var sub = await billing.Subscribe(me, request.PlanHandle, await BillingEndpointHelpers.Brands(brands), ct);
            return Results.Created($"api/subscriptions/{sub.SubscriptionId}", sub);
        });
}

public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, BillingService billing, HttpContext http) =>
                await HandleAsync(subscriptionId, billing, http.User, http.RequestAborted))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, BillingService billing, ClaimsPrincipal user, CancellationToken ct) =>
        BillingEndpointHelpers.Guard(async () =>
        {
            var me = BillingEndpointHelpers.User(user);
            if (me == null) return BillingEndpointHelpers.Unauthenticated();
            return Results.Ok(await billing.Get(me, subscriptionId, ct));
        });
}

/// <summary>Pause, resume, cancel and restart share one shape: POST api/subscriptions/{id}/{action}.</summary>
public abstract class SubscriptionActionEndpoint
{
    protected abstract string Action { get; }
    protected abstract Task<SubscriptionDto> Perform(BillingService billing, string user, int id, CancellationToken ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/" + Action,
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, BillingService billing, HttpContext http) =>
                await HandleAsync(subscriptionId, billing, http.User, http.RequestAborted))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, BillingService billing, ClaimsPrincipal user, CancellationToken ct) =>
        BillingEndpointHelpers.Guard(async () =>
        {
            var me = BillingEndpointHelpers.User(user);
            if (me == null) return BillingEndpointHelpers.Unauthenticated();
            return Results.Ok(await Perform(billing, me, subscriptionId, ct));
        });
}

public class PauseSubscriptionEndpoint : SubscriptionActionEndpoint, IEndpoint
{
    protected override string Action => "pause";
    protected override Task<SubscriptionDto> Perform(BillingService b, string u, int id, CancellationToken ct) => b.Pause(u, id, ct);
}

public class ResumeSubscriptionEndpoint : SubscriptionActionEndpoint, IEndpoint
{
    protected override string Action => "resume";
    protected override Task<SubscriptionDto> Perform(BillingService b, string u, int id, CancellationToken ct) => b.Resume(u, id, ct);
}

public class CancelSubscriptionEndpoint : SubscriptionActionEndpoint, IEndpoint
{
    protected override string Action => "cancel";
    protected override Task<SubscriptionDto> Perform(BillingService b, string u, int id, CancellationToken ct) => b.Cancel(u, id, ct);
}

public class RestartSubscriptionEndpoint : SubscriptionActionEndpoint, IEndpoint
{
    protected override string Action => "restart";
    protected override Task<SubscriptionDto> Perform(BillingService b, string u, int id, CancellationToken ct) => b.Restart(u, id, ct);
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, IRepository<CatalogBrand> brands, BillingService billing, HttpContext http) =>
                await HandleAsync(subscriptionId, request, brands, billing, http.User, http.RequestAborted))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, SwitchPlanRequest request, IRepository<CatalogBrand> brands, BillingService billing, ClaimsPrincipal user, CancellationToken ct) =>
        BillingEndpointHelpers.Guard(async () =>
        {
            var me = BillingEndpointHelpers.User(user);
            if (me == null) return BillingEndpointHelpers.Unauthenticated();
            return Results.Ok(await billing.Switch(me, subscriptionId, request.PlanHandle, await BillingEndpointHelpers.Brands(brands), ct));
        });
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, BillingService billing, HttpContext http) =>
                await HandleAsync(subscriptionId, date, billing, http.User, http.RequestAborted))
            .Produces<UsageResponse>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, string? date, BillingService billing, ClaimsPrincipal user, CancellationToken ct) =>
        BillingEndpointHelpers.Guard(async () =>
        {
            var me = BillingEndpointHelpers.User(user);
            if (me == null) return BillingEndpointHelpers.Unauthenticated();
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                return BillingEndpointHelpers.Reason(400, "date is required as YYYY-MM-DD");
            return Results.Ok(await billing.Usage(me, subscriptionId, day, ct));
        });
}

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, IRepository<CatalogBrand> brands, BillingService billing, HttpContext http) =>
                await HandleAsync(request, brands, billing, http.RequestAborted))
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(CreatePlanRequest request, IRepository<CatalogBrand> brands, BillingService billing, CancellationToken ct) =>
        BillingEndpointHelpers.Guard(async () =>
        {
            var brand = await brands.GetByIdAsync(request.BrandId);
            if (brand == null) return BillingEndpointHelpers.Reason(400, $"Brand {request.BrandId} is not in the catalog");
            var plan = await billing.CreatePlan(request.Name, request.MonthlyPrice, brand.Id, brand.Brand, ct);
            return Results.Created($"api/plans#{plan.PlanId}", plan);
        });
}

public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequest request, IRepository<CatalogBrand> brands, BillingService billing, HttpContext http) =>
                await HandleAsync(planId, request, brands, billing, http.RequestAborted))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int planId, CurrencyPriceRequest request, IRepository<CatalogBrand> brands, BillingService billing, CancellationToken ct) =>
        BillingEndpointHelpers.Guard(async () =>
            Results.Ok(await billing.SetCurrencyPrice(planId, request.Currency, request.Price, await BillingEndpointHelpers.Brands(brands), ct)));
}

public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequest request, BillingService billing, HttpContext http) =>
                await HandleAsync(subscriptionId, request, billing, http.RequestAborted))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
        BillingEndpointHelpers.Guard(async () =>
        {
            if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return BillingEndpointHelpers.Reason(400, "date is required as YYYY-MM-DD");
            return Results.Ok(await billing.SetNextBillingDate(subscriptionId, date, ct));
        });
}

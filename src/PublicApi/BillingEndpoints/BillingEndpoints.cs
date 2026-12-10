using System;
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
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record ErrorBody(int Status, string Reason);
public record PlanHandleRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal MonthlyPrice, int? BrandId, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal Price);
public record NextBillingDateRequest(string? Date);

internal static class BillingHttp
{
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>Runs a use case; a request the app cannot carry out becomes a 4xx (or 5xx) with a reason.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> body)
    {
        try { return await body(); }
        catch (BillingException ex)
        {
            return Results.Json(new ErrorBody(ex.Status, ex.Message), statusCode: ex.Status);
        }
    }

    public static IResult Bad(string reason) => Results.Json(new ErrorBody(400, reason), statusCode: 400);
}

/// <summary>GET /api/plans</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingHttp.Jwt)] (MaxioBillingService billing, HttpContext http) =>
                BillingHttp.Run(async () => Results.Ok(await billing.ListPlansAsync(http.RequestAborted))))
            .Produces<PlanListDto>().WithTags("BillingEndpoints");
}

/// <summary>POST /api/subscriptions</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingHttp.Jwt)] (PlanHandleRequest request, ClaimsPrincipal user, ShopperResolver shoppers, MaxioBillingService billing, HttpContext http) =>
                BillingHttp.Run(async () =>
                {
                    var shopper = await shoppers.ResolveAsync(user);
                    var (sub, created) = await billing.SubscribeAsync(shopper, request.PlanHandle, http.RequestAborted);
                    return created ? Results.Created($"api/subscriptions/{sub.Id}", sub) : Results.Ok(sub);
                }))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>GET /api/subscriptions/{subscriptionId}</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingHttp.Jwt)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
                BillingHttp.Run(async () => Results.Ok(await billing.GetAsync(ShopperResolver.ReferenceOf(user), subscriptionId, http.RequestAborted))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>pause / resume / cancel / restart</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, r, id, ct) => b.PauseAsync(r, id, ct));
        Map(app, "resume", (b, r, id, ct) => b.ResumeAsync(r, id, ct));
        Map(app, "cancel", (b, r, id, ct) => b.CancelAsync(r, id, ct));
        Map(app, "restart", (b, r, id, ct) => b.RestartAsync(r, id, ct));
    }

    private static void Map(IEndpointRouteBuilder app, string action,
        Func<MaxioBillingService, string, int, CancellationToken, Task<SubscriptionDto>> act) =>
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
            [Authorize(AuthenticationSchemes = BillingHttp.Jwt)] (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
                BillingHttp.Run(async () => Results.Ok(await act(billing, ShopperResolver.ReferenceOf(user), subscriptionId, http.RequestAborted))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>POST /api/subscriptions/{subscriptionId}/switch</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingHttp.Jwt)] (int subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
                BillingHttp.Run(async () => Results.Ok(await billing.SwitchAsync(ShopperResolver.ReferenceOf(user), subscriptionId, request.PlanHandle, http.RequestAborted))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>GET /api/subscriptions/{subscriptionId}/usage?date=YYYY-MM-DD</summary>
public class UsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingHttp.Jwt)] (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, HttpContext http) =>
                BillingHttp.Run(async () =>
                {
                    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                        return BillingHttp.Bad("date is required, formatted YYYY-MM-DD.");
                    return Results.Ok(await billing.UsageAsync(ShopperResolver.ReferenceOf(user), subscriptionId, day, http.RequestAborted));
                }))
            .Produces<UsageDto>().WithTags("BillingEndpoints");
}

/// <summary>POST /api/admin/plans</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingHttp.Admins, AuthenticationSchemes = BillingHttp.Jwt)] (CreatePlanRequest request, IReadRepository<CatalogBrand> brands, MaxioBillingService billing, HttpContext http) =>
                BillingHttp.Run(async () =>
                {
                    if (request.BrandId is null && string.IsNullOrWhiteSpace(request.Brand))
                        return BillingHttp.Bad("brandId or brand is required.");
                    var all = await brands.ListAsync();
                    var brand = request.BrandId is { } id
                        ? all.FirstOrDefault(b => b.Id == id)
                        : all.FirstOrDefault(b => string.Equals(b.Brand, request.Brand!.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (brand is null)
                        return Results.Json(new ErrorBody(422, "The brand is not one of the shop's catalog brands."), statusCode: 422);
                    var plan = await billing.CreatePlanAsync(brand.Id, brand.Brand, request.Name ?? "", request.MonthlyPrice, http.RequestAborted);
                    return Results.Created("api/plans", plan);
                }))
            .Produces<PlanDto>().WithTags("BillingEndpoints");
}

/// <summary>POST /api/admin/plans/{planId}/currency-prices</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingHttp.Admins, AuthenticationSchemes = BillingHttp.Jwt)] (int planId, CurrencyPriceRequest request, MaxioBillingService billing, HttpContext http) =>
                BillingHttp.Run(async () => Results.Ok(await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price, http.RequestAborted))))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
}

/// <summary>PUT /api/admin/subscriptions/{subscriptionId}/next-billing-date</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingHttp.Admins, AuthenticationSchemes = BillingHttp.Jwt)] (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, HttpContext http) =>
                BillingHttp.Run(async () =>
                {
                    if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                        return BillingHttp.Bad("date is required, formatted YYYY-MM-DD.");
                    return Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, day, http.RequestAborted));
                }))
            .Produces<NextBillingDto>().WithTags("BillingEndpoints");
}

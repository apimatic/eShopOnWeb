using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal MonthlyPrice, int BrandId);
public record CurrencyPriceRequest(string? Currency, decimal Price);
public record NextBillingDateRequest(string? Date);

internal static class BillingHttp
{
    public const string JWT = JwtBearerDefaults.AuthenticationScheme;
    public const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static IResult Fail(int status, string message) =>
        Results.Content(new ErrorDetails { StatusCode = status, Message = message }.ToString(), "application/json", statusCode: status);

    /// <summary>Runs a billing feature and turns a BillingException into its 4xx/5xx answer.</summary>
    public static async Task<IResult> Handle(MaxioBilling billing, bool isWrite, CancellationToken ct, Func<CancellationToken, Task<IResult>> work)
    {
        try { return await billing.Run(work, ct, isWrite); }
        catch (BillingException ex) { return Fail(ex.Status, ex.Message); }
    }

    public static string? Caller(ClaimsPrincipal user) => user.Identity?.Name;

    public static bool TryDate(string? text, out DateOnly date) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}

/// <summary>GET /api/plans</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingHttp.JWT)] async (MaxioBilling billing, CancellationToken ct) =>
                await BillingHttp.Handle(billing, false, ct, async c => Results.Ok(await billing.ListPlans(c))))
           .WithTags("BillingEndpoints");
}

/// <summary>POST /api/subscriptions</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingHttp.JWT)] async (SubscribeRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> users, MaxioBilling billing, CancellationToken ct) =>
            {
                var name = BillingHttp.Caller(user);
                if (name is null) return BillingHttp.Fail(401, "No identity in token.");
                var email = (await users.FindByNameAsync(name))?.Email;
                return await BillingHttp.Handle(billing, true, ct, async c =>
                    Results.Json(await billing.SubscribeAsync(name, email, request.PlanHandle, c), statusCode: 201));
            })
           .WithTags("BillingEndpoints");
}

/// <summary>GET /api/subscriptions/{subscriptionId}</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingHttp.JWT)] async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                await BillingHttp.Handle(billing, false, ct, async c => Results.Ok(await billing.GetAsync(BillingHttp.Caller(user)!, subscriptionId, c))))
           .WithTags("BillingEndpoints");
}

/// <summary>pause / resume / cancel / restart</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, u, id, c) => b.PauseAsync(u, id, c));
        Map(app, "resume", (b, u, id, c) => b.ResumeAsync(u, id, c));
        Map(app, "cancel", (b, u, id, c) => b.CancelAsync(u, id, c));
        Map(app, "restart", (b, u, id, c) => b.RestartAsync(u, id, c));
    }

    private static void Map(IEndpointRouteBuilder app, string action, Func<MaxioBilling, string, int, CancellationToken, Task<SubscriptionDto>> op) =>
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
            [Authorize(AuthenticationSchemes = BillingHttp.JWT)] async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                await BillingHttp.Handle(billing, true, ct, async c => Results.Ok(await op(billing, BillingHttp.Caller(user)!, subscriptionId, c))))
           .WithTags("BillingEndpoints");
}

/// <summary>POST /api/subscriptions/{subscriptionId}/switch</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingHttp.JWT)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                await BillingHttp.Handle(billing, true, ct, async c => Results.Ok(await billing.SwitchAsync(BillingHttp.Caller(user)!, subscriptionId, request.PlanHandle, c))))
           .WithTags("BillingEndpoints");
}

/// <summary>GET /api/subscriptions/{subscriptionId}/usage?date=YYYY-MM-DD</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingHttp.JWT)] async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
            {
                if (!BillingHttp.TryDate(date, out var day)) return BillingHttp.Fail(400, "'date' is required and must be YYYY-MM-DD.");
                return await BillingHttp.Handle(billing, false, ct, async c => Results.Ok(await billing.UsageAsync(BillingHttp.Caller(user)!, subscriptionId, day, c)));
            })
           .WithTags("BillingEndpoints");
}

/// <summary>POST /api/admin/plans</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingHttp.ADMIN, AuthenticationSchemes = BillingHttp.JWT)] async (CreatePlanRequest request, IRepository<Microsoft.eShopWeb.ApplicationCore.Entities.CatalogBrand> brands, MaxioBilling billing, CancellationToken ct) =>
            {
                var brand = await brands.GetByIdAsync(request.BrandId, ct);
                return await BillingHttp.Handle(billing, true, ct, async c =>
                    Results.Json(await billing.CreatePlanAsync(request.Name, request.MonthlyPrice, request.BrandId, brand?.Brand, c), statusCode: 201));
            })
           .WithTags("BillingEndpoints");
}

/// <summary>POST /api/admin/plans/{planId}/currency-prices</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingHttp.ADMIN, AuthenticationSchemes = BillingHttp.JWT)] async (int planId, CurrencyPriceRequest request, MaxioBilling billing, CancellationToken ct) =>
                await BillingHttp.Handle(billing, true, ct, async c => Results.Json(await billing.AddCurrencyPriceAsync(planId, request.Currency, request.Price, c), statusCode: 201)))
           .WithTags("BillingEndpoints");
}

/// <summary>PUT /api/admin/subscriptions/{subscriptionId}/next-billing-date</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingHttp.ADMIN, AuthenticationSchemes = BillingHttp.JWT)] async (int subscriptionId, NextBillingDateRequest request, MaxioBilling billing, CancellationToken ct) =>
            {
                if (!BillingHttp.TryDate(request.Date, out var day)) return BillingHttp.Fail(400, "'date' is required and must be YYYY-MM-DD.");
                return await BillingHttp.Handle(billing, true, ct, async c => Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, day, c)));
            })
           .WithTags("BillingEndpoints");
}

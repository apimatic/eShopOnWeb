using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record AddPlanRequest(string? Name, decimal? MonthlyPrice, JsonElement? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

/// <summary>Shared helpers: identity comes from the JWT, never from the request.</summary>
internal static class Billing
{
    public const string SHOPPER = JwtBearerDefaults.AuthenticationScheme;
    public const string ADMIN_ROLES = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string UserOf(ClaimsPrincipal principal) =>
        principal.FindFirstValue(ClaimTypes.Name) ?? throw new BillingException(401, "The token carries no user name.");

    public static async Task<IReadOnlyList<CatalogBrand>> Brands(IReadRepository<CatalogBrand> repo) =>
        await repo.ListAsync();

    /// <summary>Runs a call under the request's budget; reads follow the caller, writes do not.</summary>
    public static async Task<IResult> Run<T>(MaxioBillingService svc, HttpContext http, bool write,
        Func<System.Threading.CancellationToken, Task<T>> call, int okStatus = 200)
    {
        using var cts = svc.Budgeted(http.RequestAborted, write);
        T result;
        try { result = await call(cts.Token); }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            throw new BillingException(503, "The billing system did not answer in time.", write);
        }
        return okStatus == 200 ? Results.Ok(result) : Results.Json(result, statusCode: okStatus);
    }
}

public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Billing.SHOPPER)] async (MaxioBillingService svc, IReadRepository<CatalogBrand> brands, HttpContext http) =>
                await Billing.Run(svc, http, false, async ct => await svc.OfferedPlans(await Billing.Brands(brands), ct)))
            .Produces<PlanListDto>().WithTags("BillingEndpoints");
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Billing.SHOPPER)] async (SubscribeRequest request, ClaimsPrincipal principal,
                UserManager<ApplicationUser> users, MaxioBillingService svc, IReadRepository<CatalogBrand> brands, HttpContext http) =>
            {
                var name = Billing.UserOf(principal);
                var email = (await users.FindByNameAsync(name))?.Email ?? (name.Contains('@') ? name : $"{name}@users.invalid");
                return await Billing.Run(svc, http, true,
                    async ct => await svc.Subscribe(name, email, request.PlanHandle, await Billing.Brands(brands), ct), 201);
            })
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
}

public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Billing.SHOPPER)] async (int subscriptionId, ClaimsPrincipal principal, MaxioBillingService svc, HttpContext http) =>
                await Billing.Run(svc, http, false, ct => svc.GetSubscription(Billing.UserOf(principal), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        void Map(string action, Func<MaxioBillingService, string, int, System.Threading.CancellationToken, Task<SubscriptionDto>> op) =>
            app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
                [Authorize(AuthenticationSchemes = Billing.SHOPPER)] async (int subscriptionId, ClaimsPrincipal principal, MaxioBillingService svc, HttpContext http) =>
                    await Billing.Run(svc, http, true, ct => op(svc, Billing.UserOf(principal), subscriptionId, ct)))
                .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        Map("pause", (s, u, id, ct) => s.Pause(u, id, ct));
        Map("resume", (s, u, id, ct) => s.Resume(u, id, ct));
        Map("cancel", (s, u, id, ct) => s.Cancel(u, id, ct));
        Map("restart", (s, u, id, ct) => s.Restart(u, id, ct));
    }
}

public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Billing.SHOPPER)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal principal,
                MaxioBillingService svc, IReadRepository<CatalogBrand> brands, HttpContext http) =>
                await Billing.Run(svc, http, true,
                    async ct => await svc.Switch(Billing.UserOf(principal), subscriptionId, request.PlanHandle, await Billing.Brands(brands), ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Billing.SHOPPER)] async (int subscriptionId, string? date, ClaimsPrincipal principal, MaxioBillingService svc, HttpContext http) =>
            {
                if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    throw new BillingException(400, "date is required and must be a calendar date formatted YYYY-MM-DD.");
                return await Billing.Run(svc, http, false, ct => svc.UsageForDay(Billing.UserOf(principal), subscriptionId, day, ct));
            })
            .Produces<UsageDto>().WithTags("BillingEndpoints");
}

public class AddPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Billing.ADMIN_ROLES, AuthenticationSchemes = Billing.SHOPPER)] async (AddPlanRequest request,
                MaxioBillingService svc, IReadRepository<CatalogBrand> brandRepo, HttpContext http) =>
            {
                var brands = await Billing.Brands(brandRepo);
                var brand = ResolveBrand(request.Brand, brands);
                return await Billing.Run(svc, http, true, ct => svc.AddPlan(request.Name, request.MonthlyPrice, brand, brands, ct), 201);
            })
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");

    private static CatalogBrand ResolveBrand(JsonElement? raw, IReadOnlyList<CatalogBrand> brands)
    {
        string valid() => string.Join(", ", brands.Select(b => $"{b.Id}={b.Brand}"));
        if (raw is not { } el || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            throw new BillingException(422, $"brand is required. Catalog brands: {valid()}.");
        CatalogBrand? found = null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var id)) found = brands.FirstOrDefault(b => b.Id == id);
        else if (el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString()!.Trim();
            found = brands.FirstOrDefault(b => string.Equals(b.Brand, s, StringComparison.OrdinalIgnoreCase))
                ?? (int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var sid) ? brands.FirstOrDefault(b => b.Id == sid) : null);
        }
        return found ?? throw new BillingException(422, $"brand is not one of the catalog brands: {valid()}.");
    }
}

public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Billing.ADMIN_ROLES, AuthenticationSchemes = Billing.SHOPPER)] async (int planId, CurrencyPriceRequest request,
                MaxioBillingService svc, IReadRepository<CatalogBrand> brands, HttpContext http) =>
                await Billing.Run(svc, http, true,
                    async ct => await svc.SetCurrencyPrice(planId, request.Currency, request.Price, await Billing.Brands(brands), ct)))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
}

public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Billing.ADMIN_ROLES, AuthenticationSchemes = Billing.SHOPPER)] async (int subscriptionId, NextBillingDateRequest request,
                MaxioBillingService svc, HttpContext http) =>
            {
                if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    throw new BillingException(400, "date is required and must be a calendar date formatted YYYY-MM-DD.");
                return await Billing.Run(svc, http, true, ct => svc.SetNextBillingDate(subscriptionId, day, ct));
            })
            .Produces<NextBillingDateDto>().WithTags("BillingEndpoints");
}

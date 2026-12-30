using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanHandleRequest(string? PlanHandle);
public record NewPlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

/// <summary>Registers every billing route. Shopper routes need a signed-in JWT; /api/admin routes need the administrator role.</summary>
public static class BillingEndpoints
{
    private const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    private static async Task<IResult> Shopper(ClaimsPrincipal user, CancellationToken aborted, bool write,
        System.Func<string, CancellationToken, Task<IResult>> action)
    {
        var callerRef = BillingService.CallerRef(user.Identity?.Name);
        using var cts = BillingService.Bounded(aborted, write);
        return await action(callerRef, cts.Token);
    }

    private static async Task<IResult> Staff(CancellationToken aborted, System.Func<CancellationToken, Task<IResult>> action)
    {
        using var cts = BillingService.Bounded(aborted, false);
        return await action(cts.Token);
    }

    public static void MapBillingEndpoints(this IEndpointRouteBuilder app)
    {
        var shopper = app.MapGroup("api").RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = Jwt });
        var staff = app.MapGroup("api/admin").RequireAuthorization(new AuthorizeAttribute { Roles = Admin, AuthenticationSchemes = Jwt });

        shopper.MapGet("plans", (BillingService svc, CancellationToken ct) =>
            Staff(ct, async c => Results.Ok(await svc.ListPlans(c)))).WithTags("BillingEndpoints");

        shopper.MapPost("subscriptions", (PlanHandleRequest req, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
            Shopper(user, ct, true, async (r, c) =>
            {
                var (sub, created) = await svc.Subscribe(r, req.PlanHandle, c);
                return created ? Results.Created($"api/subscriptions/{sub.Id}", sub) : Results.Ok(sub);
            })).WithTags("BillingEndpoints");

        shopper.MapGet("subscriptions/{subscriptionId:int}", (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
            Shopper(user, ct, false, async (r, c) => Results.Ok(await svc.GetSubscription(r, subscriptionId, c)))).WithTags("BillingEndpoints");

        shopper.MapPost("subscriptions/{subscriptionId:int}/pause", (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
            Shopper(user, ct, false, async (r, c) => Results.Ok(await svc.Pause(r, subscriptionId, c)))).WithTags("BillingEndpoints");

        shopper.MapPost("subscriptions/{subscriptionId:int}/resume", (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
            Shopper(user, ct, false, async (r, c) => Results.Ok(await svc.Resume(r, subscriptionId, c)))).WithTags("BillingEndpoints");

        shopper.MapPost("subscriptions/{subscriptionId:int}/cancel", (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
            Shopper(user, ct, false, async (r, c) => Results.Ok(await svc.Cancel(r, subscriptionId, c)))).WithTags("BillingEndpoints");

        shopper.MapPost("subscriptions/{subscriptionId:int}/restart", (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
            Shopper(user, ct, false, async (r, c) => Results.Ok(await svc.Restart(r, subscriptionId, c)))).WithTags("BillingEndpoints");

        shopper.MapPost("subscriptions/{subscriptionId:int}/switch", (int subscriptionId, PlanHandleRequest req, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
            Shopper(user, ct, false, async (r, c) => Results.Ok(await svc.Switch(r, subscriptionId, req.PlanHandle, c)))).WithTags("BillingEndpoints");

        shopper.MapGet("subscriptions/{subscriptionId:int}/usage", (int subscriptionId, string? date, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
            Shopper(user, ct, false, async (r, c) => Results.Ok(await svc.Usage(r, subscriptionId, date, c)))).WithTags("BillingEndpoints");

        staff.MapPost("plans", (NewPlanRequest req, BillingService svc, CancellationToken ct) =>
            Staff(ct, async c =>
            {
                var (plan, created) = await svc.CreatePlan(req.Name, req.MonthlyPrice, req.Brand, req.BrandId, c);
                return created ? Results.Created($"api/plans", plan) : Results.Ok(plan);
            })).WithTags("BillingEndpoints");

        staff.MapPost("plans/{planId:int}/currency-prices", (int planId, CurrencyPriceRequest req, BillingService svc, CancellationToken ct) =>
            Staff(ct, async c => Results.Ok(await svc.SetCurrencyPrice(planId, req.Currency, req.Price, c)))).WithTags("BillingEndpoints");

        staff.MapPut("subscriptions/{subscriptionId:int}/next-billing-date", (int subscriptionId, NextBillingDateRequest req, BillingService svc, CancellationToken ct) =>
            Staff(ct, async c => Results.Ok(await svc.SetNextBillingDate(subscriptionId, req.Date, c)))).WithTags("BillingEndpoints");
    }
}

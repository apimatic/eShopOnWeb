using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal static class BillingAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string CallerName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? throw new BillingException(401, "The token carries no user name.");
}

/// <summary>Shopper-facing plan and subscription endpoints.</summary>
public class ShopperBillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.ListPlans(ct)))
            .Produces<PlanListResponse>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
            {
                var (sub, created) = await svc.Subscribe(BillingAuth.CallerName(user), request.PlanHandle, ct);
                return created ? Results.Created($"api/subscriptions/{sub.Id}", sub) : Results.Ok(sub);
            })
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Get(BillingAuth.CallerName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Pause(BillingAuth.CallerName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Resume(BillingAuth.CallerName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Cancel(BillingAuth.CallerName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Restart(BillingAuth.CallerName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Switch(BillingAuth.CallerName(user), subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Usage(BillingAuth.CallerName(user), subscriptionId, date, ct)))
            .Produces<UsageResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff-only plan and billing-date endpoints (administrator role).</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admins, AuthenticationSchemes = BillingAuth.Scheme)] async (CreatePlanRequest request, BillingService svc, CancellationToken ct) =>
            {
                var (plan, created) = await svc.CreatePlan(request, ct);
                return created ? Results.Created($"api/plans/{plan.Handle}", plan) : Results.Ok(plan);
            })
            .Produces<PlanDto>().WithTags("BillingAdminEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admins, AuthenticationSchemes = BillingAuth.Scheme)] async (int planId, CurrencyPriceRequest request, BillingService svc, CancellationToken ct) =>
            {
                var (price, created) = await svc.AddCurrencyPrice(planId, request, ct);
                return created ? Results.Created($"api/admin/plans/{planId}/currency-prices/{price.Currency}", price) : Results.Ok(price);
            })
            .Produces<CurrencyPriceDto>().WithTags("BillingAdminEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admins, AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, NextBillingDateRequest request, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingAdminEndpoints");
    }
}

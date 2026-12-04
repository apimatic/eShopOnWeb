using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Shopper-facing plan and subscription endpoints. Identity comes from the JWT.</summary>
public class ShopperBillingEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    private const string Tag = "BillingEndpoints";

    private static string UserOf(ClaimsPrincipal p) =>
        p.FindFirstValue(ClaimTypes.Name) ?? throw new BillingException(401, "the token carries no user name.");

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Jwt)] async (BillingService s, CancellationToken ct) =>
                Results.Ok(await s.ListPlans(ct)))
            .Produces<PlanListResponse>().WithTags(Tag);

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Jwt)] async (SubscribeRequest r, ClaimsPrincipal u, BillingService s, CancellationToken ct) =>
            {
                var dto = await s.Subscribe(UserOf(u), r, ct);
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            }).Produces<SubscriptionDto>(201).WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal u, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.GetSubscription(UserOf(u), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal u, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.Pause(UserOf(u), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal u, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.Resume(UserOf(u), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal u, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.Cancel(UserOf(u), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal u, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.Restart(UserOf(u), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, SwitchRequest r, ClaimsPrincipal u, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.Switch(UserOf(u), subscriptionId, r, ct)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, string? date, ClaimsPrincipal u, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.GetUsage(UserOf(u), subscriptionId, date, ct)))
            .Produces<UsageDayResponse>().WithTags(Tag);
    }
}

/// <summary>Staff-only billing endpoints (administrator role).</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Tag = "BillingAdminEndpoints";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (CreatePlanRequest r, BillingService s, CancellationToken ct) =>
            {
                var plan = await s.CreatePlan(r, ct);
                return Results.Created($"api/admin/plans/{plan.Id}", plan);
            }).Produces<PlanDto>(201).WithTags(Tag);

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (int planId, CurrencyPriceRequest r, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.AddCurrencyPrice(planId, r, ct)))
            .Produces<PlanDto>().WithTags(Tag);

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (int subscriptionId, NextBillingDateRequest r, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.SetNextBillingDate(subscriptionId, r, ct)))
            .Produces<SubscriptionDto>().WithTags(Tag);
    }
}

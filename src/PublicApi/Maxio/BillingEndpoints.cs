using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription billing (Maxio is the system of record). The shopper's identity comes from the JWT name claim;
/// staff routes require the Administrators role.
/// </summary>
public class BillingEndpoints : IEndpoint
{
    private const string SCHEME = JwtBearerDefaults.AuthenticationScheme;
    private const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    private static string Identity(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? throw new BillingException(401, "The token carries no user identity.");

    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string tag = "BillingEndpoints";

        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = SCHEME)] async (BillingService s) => Results.Ok(await s.ListPlans()))
            .Produces<ListPlansResponse>().WithTags(tag);

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = SCHEME)] async (SubscribeRequest r, ClaimsPrincipal u, BillingService s) =>
            {
                var sub = await s.Subscribe(Identity(u), r.PlanHandle);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            })
            .Produces<SubscriptionDto>(201).WithTags(tag);

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal u, BillingService s) =>
                Results.Ok(await s.GetSubscription(Identity(u), subscriptionId)))
            .Produces<SubscriptionDto>().WithTags(tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal u, BillingService s) =>
                Results.Ok(await s.Pause(Identity(u), subscriptionId)))
            .Produces<SubscriptionDto>().WithTags(tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal u, BillingService s) =>
                Results.Ok(await s.Resume(Identity(u), subscriptionId)))
            .Produces<SubscriptionDto>().WithTags(tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal u, BillingService s) =>
                Results.Ok(await s.Cancel(Identity(u), subscriptionId)))
            .Produces<SubscriptionDto>().WithTags(tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal u, BillingService s) =>
                Results.Ok(await s.Restart(Identity(u), subscriptionId)))
            .Produces<SubscriptionDto>().WithTags(tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, SwitchPlanRequest r, ClaimsPrincipal u, BillingService s) =>
                Results.Ok(await s.Switch(Identity(u), subscriptionId, r.PlanHandle)))
            .Produces<SubscriptionDto>().WithTags(tag);

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, string? date, ClaimsPrincipal u, BillingService s) =>
                Results.Ok(await s.Usage(Identity(u), subscriptionId, date)))
            .Produces<UsageResponse>().WithTags(tag);

        app.MapPost("api/admin/plans",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = SCHEME)] async (CreatePlanRequest r, BillingService s) =>
            {
                var plan = await s.CreatePlan(r);
                return Results.Created($"api/plans#{plan.Id}", plan);
            })
            .Produces<PlanDto>(201).WithTags(tag);

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = SCHEME)] async (int planId, CurrencyPriceRequest r, BillingService s) =>
                Results.Ok(await s.SetCurrencyPrice(planId, r)))
            .Produces<CurrencyPriceDto>().WithTags(tag);

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = SCHEME)] async (int subscriptionId, NextBillingDateRequest r, BillingService s) =>
                Results.Ok(await s.SetNextBillingDate(subscriptionId, r.Date)))
            .Produces<SubscriptionDto>().WithTags(tag);
    }
}

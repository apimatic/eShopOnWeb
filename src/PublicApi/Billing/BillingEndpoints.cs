using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing endpoints (Maxio is the system of record). Shopper routes take the caller from the JWT;
/// staff routes require the administrator role.
/// </summary>
public class BillingEndpoints : IEndpoint
{
    private const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    private const string Tag = "BillingEndpoints";

    private static string? UserName(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        // shopper
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Scheme)] async (BillingService s, HttpContext c) =>
                Results.Ok(await s.ListPlansAsync(c.RequestAborted)))
            .Produces<ListPlansResponse>().WithTags(Tag);

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Scheme)] async (SubscribeRequest r, BillingService s, ClaimsPrincipal u, HttpContext c) =>
            {
                var dto = await s.SubscribeAsync(UserName(u)!, r?.PlanHandle, c.RequestAborted);
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            }).Produces<SubscriptionDto>(201).WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, BillingService s, ClaimsPrincipal u, HttpContext c) =>
                Results.Ok(await s.GetSubscriptionAsync(UserName(u)!, subscriptionId, c.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, BillingService s, ClaimsPrincipal u, HttpContext c) =>
                Results.Ok(await s.PauseAsync(UserName(u)!, subscriptionId, c.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, BillingService s, ClaimsPrincipal u, HttpContext c) =>
                Results.Ok(await s.ResumeAsync(UserName(u)!, subscriptionId, c.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, BillingService s, ClaimsPrincipal u, HttpContext c) =>
                Results.Ok(await s.CancelAsync(UserName(u)!, subscriptionId, c.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, BillingService s, ClaimsPrincipal u, HttpContext c) =>
                Results.Ok(await s.RestartAsync(UserName(u)!, subscriptionId, c.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, SwitchPlanRequest r, BillingService s, ClaimsPrincipal u, HttpContext c) =>
                Results.Ok(await s.SwitchPlanAsync(UserName(u)!, subscriptionId, r?.PlanHandle, c.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, string? date, BillingService s, ClaimsPrincipal u, HttpContext c) =>
                Results.Ok(await s.UsageAsync(UserName(u)!, subscriptionId, date, c.RequestAborted)))
            .Produces<UsageDto>().WithTags(Tag);

        // staff
        const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] async (CreatePlanRequest r, BillingService s, HttpContext c) =>
            {
                var dto = await s.CreatePlanAsync(r ?? new CreatePlanRequest(), c.RequestAborted);
                return Results.Created($"api/plans", dto);
            }).Produces<PlanDto>(201).WithTags(Tag);

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] async (int planId, CurrencyPriceRequest r, BillingService s, HttpContext c) =>
                Results.Ok(await s.AddCurrencyPriceAsync(planId, r ?? new CurrencyPriceRequest(), c.RequestAborted)))
            .Produces<CurrencyPriceDto>().WithTags(Tag);

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] async (int subscriptionId, NextBillingDateRequest r, BillingService s, HttpContext c) =>
                Results.Ok(await s.SetNextBillingDateAsync(subscriptionId, r?.Date, c.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags(Tag);
    }
}

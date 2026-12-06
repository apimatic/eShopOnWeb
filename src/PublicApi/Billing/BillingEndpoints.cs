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

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

/// <summary>Shopper billing endpoints: the caller is the JWT's user.</summary>
public class ShopperBillingEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    private const string Tag = "BillingEndpoints";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Jwt)] async (MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.ListPlans(ct))).WithTags(Tag);

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Jwt)] async (SubscribeRequest r, ClaimsPrincipal u, MaxioBillingService s, CancellationToken ct) =>
            {
                var sub = await s.Subscribe(MaxioBillingService.BuyerOf(u), r.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            }).WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal u, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.GetSubscription(MaxioBillingService.BuyerOf(u), subscriptionId, ct))).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal u, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.Pause(MaxioBillingService.BuyerOf(u), subscriptionId, ct))).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal u, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.Resume(MaxioBillingService.BuyerOf(u), subscriptionId, ct))).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal u, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.Cancel(MaxioBillingService.BuyerOf(u), subscriptionId, ct))).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal u, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.Restart(MaxioBillingService.BuyerOf(u), subscriptionId, ct))).WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, SwitchPlanRequest r, ClaimsPrincipal u, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.Switch(MaxioBillingService.BuyerOf(u), subscriptionId, r.PlanHandle, ct))).WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, string? date, ClaimsPrincipal u, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.UsageForDay(MaxioBillingService.BuyerOf(u), subscriptionId, date, ct))).WithTags(Tag);
    }
}

/// <summary>Staff billing endpoints: administrators only.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    private const string Tag = "BillingEndpoints";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] async (CreatePlanRequest r, MaxioBillingService s, CancellationToken ct) =>
            {
                var plan = await s.CreatePlan(r.Name, r.MonthlyPrice, r.BrandId, ct);
                return Results.Created($"api/plans", plan);
            }).WithTags(Tag);

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] async (int planId, CurrencyPriceRequest r, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.AddCurrencyPrice(planId, r.Currency, r.Price, ct))).WithTags(Tag);

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] async (int subscriptionId, NextBillingDateRequest r, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.SetNextBillingDate(subscriptionId, r.Date, ct))).WithTags(Tag);
    }
}

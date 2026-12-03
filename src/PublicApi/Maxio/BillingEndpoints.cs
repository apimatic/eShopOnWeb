using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscription billing endpoints, backed by Maxio. Shopper routes need any signed-in user (identity from the
/// JWT name claim); /api/admin routes need the Administrators role.
/// </summary>
public class BillingEndpoints : IEndpoint
{
    private const string SHOPPER = "BillingEndpoints";
    private const string STAFF = "BillingAdminEndpoints";

    private static string? Caller(HttpContext ctx) => ctx.User.FindFirstValue(ClaimTypes.Name);

    private static IResult BadRequest(string reason) =>
        throw new MaxioBillingException(400, reason);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        var shopper = new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme };
        var staff = new AuthorizeAttribute
        {
            Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
            AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
        };

        app.MapGet("api/plans",
            async (MaxioBillingService s, CancellationToken ct) => Results.Ok(await s.ListPlans(ct)))
            .WithMetadata(shopper).Produces<PlanListDto>().WithTags(SHOPPER);

        app.MapPost("api/subscriptions",
            async (SubscribeRequest r, HttpContext ctx, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.Subscribe(Caller(ctx), r.PlanHandle, ct)))
            .WithMetadata(shopper).Produces<SubscriptionDto>().WithTags(SHOPPER);

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            async (int subscriptionId, HttpContext ctx, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.GetSubscription(Caller(ctx), subscriptionId, ct)))
            .WithMetadata(shopper).Produces<SubscriptionDto>().WithTags(SHOPPER);

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            async (int subscriptionId, HttpContext ctx, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.Pause(Caller(ctx), subscriptionId, ct)))
            .WithMetadata(shopper).Produces<SubscriptionDto>().WithTags(SHOPPER);

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            async (int subscriptionId, HttpContext ctx, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.Resume(Caller(ctx), subscriptionId, ct)))
            .WithMetadata(shopper).Produces<SubscriptionDto>().WithTags(SHOPPER);

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            async (int subscriptionId, HttpContext ctx, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.Cancel(Caller(ctx), subscriptionId, ct)))
            .WithMetadata(shopper).Produces<SubscriptionDto>().WithTags(SHOPPER);

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            async (int subscriptionId, HttpContext ctx, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.Restart(Caller(ctx), subscriptionId, ct)))
            .WithMetadata(shopper).Produces<SubscriptionDto>().WithTags(SHOPPER);

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            async (int subscriptionId, SwitchPlanRequest r, HttpContext ctx, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.Switch(Caller(ctx), subscriptionId, r.PlanHandle, ct)))
            .WithMetadata(shopper).Produces<SubscriptionDto>().WithTags(SHOPPER);

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            async (int subscriptionId, string? date, HttpContext ctx, MaxioBillingService s, CancellationToken ct) =>
            {
                if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var day))
                    return BadRequest("date is required and must be a real calendar date in YYYY-MM-DD form.");
                return Results.Ok(await s.Usage(Caller(ctx), subscriptionId, day, ct));
            })
            .WithMetadata(shopper).Produces<UsageDto>().WithTags(SHOPPER);

        app.MapPost("api/admin/plans",
            async (CreatePlanRequest r, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.CreatePlan(r.Name, r.MonthlyPrice, r.BrandId, ct)))
            .WithMetadata(staff).Produces<PlanDto>().WithTags(STAFF);

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            async (int planId, CurrencyPriceRequest r, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.SetCurrencyPrice(planId, r.Currency, r.Price, ct)))
            .WithMetadata(staff).Produces<CurrencyPriceDto>().WithTags(STAFF);

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            async (int subscriptionId, NextBillingDateRequest r, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.SetNextBillingDate(subscriptionId, r.Date, ct)))
            .WithMetadata(staff).Produces<SubscriptionDto>().WithTags(STAFF);
    }
}

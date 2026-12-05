using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Routes for the shopper and staff billing features, backed by <see cref="MaxioBillingService"/>.</summary>
public class BillingEndpoints : IEndpoint
{
    private const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string JWT = JwtBearerDefaults.AuthenticationScheme;

    private static string Caller(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name ?? user.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token carries no user name.");
        return name;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        // 1. Plans
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JWT)] async (MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.GetPlansAsync(ct)))
            .WithTags("BillingEndpoints");

        // 2. Subscribe
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JWT)] async (PlanHandleRequest request, ClaimsPrincipal user, MaxioBillingService s, CancellationToken ct) =>
            {
                var sub = await s.SubscribeAsync(Caller(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            })
            .WithTags("BillingEndpoints");

        // 3. Subscription page
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.GetSubscriptionAsync(Caller(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        // 4. Pause / resume
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.PauseAsync(Caller(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.ResumeAsync(Caller(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        // 5. Cancel / restart
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.CancelAsync(Caller(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, ClaimsPrincipal user, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.RestartAsync(Caller(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        // 6. Switch plan
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.SwitchAsync(Caller(user), subscriptionId, request.PlanHandle, ct)))
            .WithTags("BillingEndpoints");

        // 7. Usage for a day
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.GetUsageAsync(Caller(user), subscriptionId, date, ct)))
            .WithTags("BillingEndpoints");

        // 8. New plans (staff)
        app.MapPost("api/admin/plans",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] async (CreatePlanRequest request, MaxioBillingService s, CancellationToken ct) =>
            {
                var plan = await s.CreatePlanAsync(request.Name, request.MonthlyPrice, request.Brand, ct);
                return Results.Created($"api/plans", plan);
            })
            .WithTags("BillingEndpoints");

        // 9. Price in another currency (staff)
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] async (int planId, CurrencyPriceRequest request, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct)))
            .WithTags("BillingEndpoints");

        // 10. Next billing date (staff)
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] async (int subscriptionId, NextBillingDateRequest request, MaxioBillingService s, CancellationToken ct) =>
                Results.Ok(await s.SetNextBillingDateAsync(subscriptionId, request.Date, ct)))
            .WithTags("BillingEndpoints");
    }
}

using System;
using System.Globalization;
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

/// <summary>
/// Subscription billing (Maxio) endpoints. Shoppers are identified by the JWT name claim; staff routes need the
/// administrator role. Anything the app can't carry out answers 4xx with a reason (see ExceptionMiddleware).
/// </summary>
public class BillingEndpoints : IEndpoint
{
    private const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    private static string Caller(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value is { Length: > 0 } name
            ? name
            : throw new BillingException(401, "The token carries no user name.");

    private static int Id(string subscriptionId) =>
        int.TryParse(subscriptionId, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id
            : throw new BillingException(404, "Subscription not found.");

    private static DateTime ParseDate(string? text, string field) =>
        DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : throw new BillingException(400, $"{field} must be a date formatted YYYY-MM-DD.");

    public void AddRoute(IEndpointRouteBuilder app)
    {
        // 1. plans
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Jwt)] async (BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.ListPlans(ct)))
            .WithTags("BillingEndpoints");

        // 2. subscribe
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Jwt)] async (SubscribeRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
            {
                var sub = await svc.Subscribe(Caller(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.SubscriptionId}", sub);
            })
            .WithTags("BillingEndpoints");

        // 3. subscription page
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = Jwt)] async (string subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.GetSubscription(Caller(user), Id(subscriptionId), ct)))
            .WithTags("BillingEndpoints");

        // 4. pause / resume
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = Jwt)] async (string subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Pause(Caller(user), Id(subscriptionId), ct)))
            .WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = Jwt)] async (string subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Resume(Caller(user), Id(subscriptionId), ct)))
            .WithTags("BillingEndpoints");

        // 5. cancel / restart
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = Jwt)] async (string subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Cancel(Caller(user), Id(subscriptionId), ct)))
            .WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = Jwt)] async (string subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Restart(Caller(user), Id(subscriptionId), ct)))
            .WithTags("BillingEndpoints");

        // 6. switch plan
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = Jwt)] async (string subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Switch(Caller(user), Id(subscriptionId), request.PlanHandle, ct)))
            .WithTags("BillingEndpoints");

        // 7. usage for a day
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = Jwt)] async (string subscriptionId, string? date, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.Usage(Caller(user), Id(subscriptionId), ParseDate(date, "date"), ct)))
            .WithTags("BillingEndpoints");

        // 8. new plan (staff)
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] async (CreatePlanRequest request, BillingService svc, CancellationToken ct) =>
            {
                var plan = await svc.CreatePlan(request.Name, request.MonthlyPrice, request.Brand, ct);
                return Results.Created($"api/plans", plan);
            })
            .WithTags("BillingEndpoints");

        // 9. currency price (staff)
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] async (string planId, CurrencyPriceRequest request, BillingService svc, CancellationToken ct) =>
            {
                if (!int.TryParse(planId, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    throw new BillingException(404, "Plan not found.");
                return Results.Ok(await svc.AddCurrencyPrice(id, request.Currency, request.Price, ct));
            })
            .WithTags("BillingEndpoints");

        // 10. next billing date (staff)
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] async (string subscriptionId, NextBillingDateRequest request, BillingService svc, CancellationToken ct) =>
                Results.Ok(await svc.SetNextBillingDate(Id(subscriptionId), ParseDate(request.Date, "date"), ct)))
            .WithTags("BillingEndpoints");
    }
}

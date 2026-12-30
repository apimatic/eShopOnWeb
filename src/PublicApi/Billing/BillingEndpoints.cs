using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing endpoints (shopper features): plans, subscribe, view, pause/resume, cancel/restart, switch, usage.
/// </summary>
public class SubscriptionEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public static async Task<IResult> Guard(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (BillingException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
        }
    }

    private static string User(ClaimsPrincipal p) =>
        p.FindFirstValue(ClaimTypes.Name) ?? throw new BillingException(401, "The token carries no user name.");

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans", [Authorize(AuthenticationSchemes = Jwt)] (BillingService svc) =>
            Guard(async () => Results.Ok(await svc.ListPlans()))).WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions", [Authorize(AuthenticationSchemes = Jwt)] (SubscribeRequest request, ClaimsPrincipal user, BillingService svc) =>
            Guard(async () =>
            {
                var dto = await svc.Subscribe(User(user), request?.PlanHandle);
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            })).WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}", [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, BillingService svc) =>
            Guard(async () => Results.Ok(await svc.GetSubscription(User(user), subscriptionId)))).WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause", [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, BillingService svc) =>
            Guard(async () => Results.Ok(await svc.Pause(User(user), subscriptionId)))).WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume", [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, BillingService svc) =>
            Guard(async () => Results.Ok(await svc.Resume(User(user), subscriptionId)))).WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel", [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, BillingService svc) =>
            Guard(async () => Results.Ok(await svc.Cancel(User(user), subscriptionId)))).WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart", [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, BillingService svc) =>
            Guard(async () => Results.Ok(await svc.Restart(User(user), subscriptionId)))).WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch", [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService svc) =>
            Guard(async () => Results.Ok(await svc.Switch(User(user), subscriptionId, request?.PlanHandle)))).WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage", [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, string? date, ClaimsPrincipal user, BillingService svc) =>
            Guard(async () => Results.Ok(await svc.Usage(User(user), subscriptionId, date)))).WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Staff billing endpoints (administrators only): new plans, currency prices, next billing date.
/// </summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans", [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (CreatePlanRequest request, BillingService svc) =>
            SubscriptionEndpoints.Guard(async () =>
            {
                var plan = await svc.CreatePlan(request?.Name, request?.Price, request?.Brand);
                return Results.Created($"api/plans/{plan.Handle}", plan);
            })).WithTags("AdminBillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices", [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (int planId, CurrencyPriceRequest request, BillingService svc) =>
            SubscriptionEndpoints.Guard(async () =>
                Results.Created($"api/admin/plans/{planId}/currency-prices", await svc.AddCurrencyPrice(planId, request?.Currency, request?.Price))))
            .WithTags("AdminBillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date", [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (int subscriptionId, NextBillingDateRequest request, BillingService svc) =>
            SubscriptionEndpoints.Guard(async () => Results.Ok(await svc.SetNextBillingDate(subscriptionId, request?.Date))))
            .WithTags("AdminBillingEndpoints");
    }
}

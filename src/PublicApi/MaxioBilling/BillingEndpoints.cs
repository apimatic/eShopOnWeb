using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

internal static class BillingEndpointSupport
{
    public const string SHOPPER = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name);

    public static IResult Error(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    public static async Task<IResult> Run(ClaimsPrincipal user, bool needsUser, Func<string, Task<IResult>> action)
    {
        var name = UserName(user);
        if (needsUser && string.IsNullOrWhiteSpace(name)) return Error(401, "The token carries no user name.");
        try
        {
            return await action(name ?? string.Empty);
        }
        catch (BillingException ex)
        {
            return Error(ex.Status, ex.Message);
        }
    }
}

/// <summary>Registers the billing routes. Each route is one thin handler over <see cref="BillingService"/>.</summary>
public class BillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string scheme = BillingEndpointSupport.SHOPPER;
        const string admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

        // 1. plans
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = scheme)] (ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointSupport.Run(user, true, async _ => Results.Ok(await svc.Begin(ct).ListPlans())))
            .Produces<PlanListResponse>().WithTags("BillingEndpoints");

        // 2. subscribe
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = scheme)] (SubscribeRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointSupport.Run(user, true, async name =>
                {
                    var dto = await svc.Begin(ct).Subscribe(name, request?.PlanHandle);
                    return Results.Created($"api/subscriptions/{dto.Id}", dto);
                }))
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");

        // 3. subscription page
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointSupport.Run(user, true, async name => Results.Ok(await svc.Begin(ct).GetSubscription(name, subscriptionId))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        // 4. pause / resume
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointSupport.Run(user, true, async name => Results.Ok(await svc.Begin(ct).Pause(name, subscriptionId))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointSupport.Run(user, true, async name => Results.Ok(await svc.Begin(ct).Resume(name, subscriptionId))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        // 5. cancel / restart
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointSupport.Run(user, true, async name => Results.Ok(await svc.Begin(ct).Cancel(name, subscriptionId))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointSupport.Run(user, true, async name => Results.Ok(await svc.Begin(ct).Restart(name, subscriptionId))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        // 6. switch plan
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointSupport.Run(user, true, async name => Results.Ok(await svc.Begin(ct).Switch(name, subscriptionId, request?.PlanHandle))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        // 7. usage for a day
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = scheme)] (int subscriptionId, string? date, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointSupport.Run(user, true, async name => Results.Ok(await svc.Begin(ct).Usage(name, subscriptionId, date))))
            .Produces<UsageResponse>().WithTags("BillingEndpoints");

        // 8. new plans (staff)
        app.MapPost("api/admin/plans",
            [Authorize(Roles = admins, AuthenticationSchemes = scheme)] (CreatePlanRequest request, ClaimsPrincipal user, BillingService svc, IReadRepository<Microsoft.eShopWeb.ApplicationCore.Entities.CatalogBrand> brands, CancellationToken ct) =>
                BillingEndpointSupport.Run(user, false, async _ =>
                {
                    var plan = await svc.Begin(ct).CreatePlan(request?.Name, request?.MonthlyPrice, request?.Brand, brands);
                    return Results.Created($"api/plans", plan);
                }))
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");

        // 9. currency price (staff)
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = admins, AuthenticationSchemes = scheme)] (int planId, CurrencyPriceRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointSupport.Run(user, false, async _ => Results.Ok(await svc.Begin(ct).SetCurrencyPrice(planId, request?.Currency, request?.Price))))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");

        // 10. next billing date (staff)
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = admins, AuthenticationSchemes = scheme)] (int subscriptionId, NextBillingDateRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointSupport.Run(user, false, async _ => Results.Ok(await svc.Begin(ct).SetNextBillingDate(subscriptionId, request?.Date))))
            .Produces<NextBillingDateDto>().WithTags("BillingEndpoints");
    }
}

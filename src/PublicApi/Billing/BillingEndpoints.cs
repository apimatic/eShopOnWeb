using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Shopper-facing subscription endpoints. The caller is whoever the JWT says they are.
/// </summary>
public class SubscriptionEndpoints : IEndpoint
{
    private const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = SCHEME)] async (BillingService s, CancellationToken ct) =>
                    Results.Ok(await s.ListPlans(ct)))
            .Produces<PlanListResponse>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = SCHEME)] async (SubscribeRequest request, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                {
                    var dto = await s.Subscribe(user.Identity?.Name, request.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{dto.Id}", dto);
                })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created).WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
                [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                    Results.Ok(await s.GetSubscription(user.Identity?.Name, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
                [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                    Results.Ok(await s.Pause(user.Identity?.Name, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
                [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                    Results.Ok(await s.Resume(user.Identity?.Name, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
                [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                    Results.Ok(await s.Cancel(user.Identity?.Name, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
                [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                    Results.Ok(await s.Restart(user.Identity?.Name, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
                [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, SwitchRequest request, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                    Results.Ok(await s.Switch(user.Identity?.Name, subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
                [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                    Results.Ok(await s.Usage(user.Identity?.Name, subscriptionId, date, ct)))
            .Produces<UsageDto>().WithTags("SubscriptionEndpoints");
    }
}

/// <summary>
/// Staff endpoints: the administrator role the project already uses.
/// </summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = ADMIN, AuthenticationSchemes = SCHEME)] async (CreatePlanRequest request, BillingService s, CancellationToken ct) =>
                {
                    var plan = await s.CreatePlan(request, ct);
                    return Results.Created($"api/plans#{plan.Handle}", plan);
                })
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("AdminBillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
                [Authorize(Roles = ADMIN, AuthenticationSchemes = SCHEME)] async (int planId, CurrencyPriceRequest request, BillingService s, CancellationToken ct) =>
                    Results.Created($"api/admin/plans/{planId}/currency-prices", await s.AddCurrencyPrice(planId, request, ct)))
            .Produces<CurrencyPriceDto>(StatusCodes.Status201Created).WithTags("AdminBillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
                [Authorize(Roles = ADMIN, AuthenticationSchemes = SCHEME)] async (int subscriptionId, NextBillingDateRequest request, BillingService s, CancellationToken ct) =>
                    Results.Ok(await s.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>().WithTags("AdminBillingEndpoints");
    }
}

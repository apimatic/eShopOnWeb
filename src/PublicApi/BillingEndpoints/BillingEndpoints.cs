using System;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Subscription billing endpoints (Maxio is the system of record). Identity and role come from the JWT;
/// refusals are thrown as <see cref="BillingException"/> and answered as 4xx by ExceptionMiddleware.
/// </summary>
public class BillingEndpoints : IEndpoint
{
    private const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    private const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        // Shopper features
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Scheme)] async (BillingService s, CancellationToken ct) =>
                Results.Ok(await s.ListPlans(ct)))
            .Produces<ListPlansResponse>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Scheme)] async (SubscribeRequest request, HttpContext http, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.Subscribe(http.User, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, HttpContext http, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.Get(http.User, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, HttpContext http, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.Pause(http.User, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, HttpContext http, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.Resume(http.User, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, HttpContext http, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.Cancel(http.User, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, HttpContext http, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.Restart(http.User, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, SwitchPlanRequest request, HttpContext http, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.Switch(http.User, subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, string? date, HttpContext http, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.Usage(http.User, subscriptionId, date, ct)))
            .Produces<UsageResponse>().WithTags("BillingEndpoints");

        // Staff features
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] async (CreatePlanRequest request, BillingService s, CancellationToken ct) =>
                Results.Created("api/plans", await s.CreatePlan(request, ct)))
            .Produces<PlanDto>(StatusCodes.Status201Created).WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] async (int planId, CurrencyPriceRequest request, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.SetCurrencyPrice(planId, request, ct)))
            .WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] async (int subscriptionId, NextBillingDateRequest request, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

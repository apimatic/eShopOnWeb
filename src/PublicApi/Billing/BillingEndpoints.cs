using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Shopper endpoints: identity comes from the JWT; failures surface as 4xx with a reason (ExceptionMiddleware).</summary>
public class BillingEndpoints : IEndpoint
{
    private const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = SCHEME)] async (BillingService s, CancellationToken ct) =>
                Results.Ok(await s.ListPlansAsync(ct)))
            .Produces<PlansResponse>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = SCHEME)] async (SubscribeRequest request, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
            {
                var dto = await s.SubscribeAsync(user, request, ct);
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            })
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.GetSubscriptionAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.PauseAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.ResumeAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.CancelAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.RestartAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.SwitchAsync(user, subscriptionId, request, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.UsageForDayAsync(user, subscriptionId, date, ct)))
            .Produces<UsageResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff endpoints: administrators only, exactly like the catalog item endpoints.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = SCHEME)] async (CreatePlanRequest request, AdminBillingService s, CancellationToken ct) =>
            {
                var plan = await s.CreatePlanAsync(request, ct);
                return Results.Created($"api/plans", plan);
            })
            .Produces<PlanDto>(201).WithTags("AdminBillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = SCHEME)] async (int planId, CurrencyPriceRequest request, AdminBillingService s, CancellationToken ct) =>
                Results.Ok(await s.SetCurrencyPriceAsync(planId, request, ct)))
            .Produces<CurrencyPriceResponse>().WithTags("AdminBillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = SCHEME)] async (int subscriptionId, NextBillingDateRequest request, AdminBillingService s, CancellationToken ct) =>
                Results.Ok(await s.SetNextBillingDateAsync(subscriptionId, request, ct)))
            .Produces<NextBillingDateResponse>().WithTags("AdminBillingEndpoints");
    }
}

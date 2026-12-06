using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class PlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public int? BrandId { get; set; }
}

public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    public string? Date { get; set; }
}

/// <summary>Shopper endpoints: plans and subscriptions. Identity comes from the JWT.</summary>
public class ShopperBillingEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Jwt)] async (BillingService s, CancellationToken ct) =>
                Results.Ok(await s.ListPlansAsync(ct)))
            .Produces<PlansResponse>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Jwt)] async (PlanRequest request, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
            {
                var dto = await s.SubscribeAsync(user, request?.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            })
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.GetSubscriptionAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.PauseAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.ResumeAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.CancelAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.RestartAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, PlanRequest request, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.SwitchAsync(user, subscriptionId, request?.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.UsageAsync(user, subscriptionId, date, ct)))
            .Produces<UsageResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff endpoints (administrator role).</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (CreatePlanRequest request, BillingService s, CancellationToken ct) =>
            {
                var plan = await s.CreatePlanAsync(request?.Name, request?.MonthlyPrice, request?.BrandId, ct);
                return Results.Created($"api/plans/{plan.Id}", plan);
            })
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (int planId, CurrencyPriceRequest request, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.SetCurrencyPriceAsync(planId, request?.Currency, request?.Price, ct)))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (int subscriptionId, NextBillingDateRequest request, BillingService s, CancellationToken ct) =>
                Results.Ok(await s.SetNextBillingDateAsync(subscriptionId, request?.Date, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

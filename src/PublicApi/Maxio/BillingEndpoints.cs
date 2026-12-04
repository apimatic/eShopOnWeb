using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Shopper-facing billing endpoints (any signed-in user).</summary>
public class SubscriptionEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = Jwt)] async (BillingService svc, CancellationToken ct) =>
                    Results.Ok(await svc.ListPlansAsync(ct)))
            .Produces<ListPlansResponse>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = Jwt)] async (SubscribeRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                {
                    var dto = await svc.SubscribeAsync(user, request.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{dto.Id}", dto);
                })
            .Produces<SubscriptionDto>(201).WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
                [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                    Results.Ok(await svc.GetAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
                [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                    Results.Ok(await svc.PauseAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
                [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                    Results.Ok(await svc.ResumeAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
                [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                    Results.Ok(await svc.CancelAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
                [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                    Results.Ok(await svc.RestartAsync(user, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
                [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                    Results.Ok(await svc.SwitchAsync(user, subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
                [Authorize(AuthenticationSchemes = Jwt)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                    Results.Ok(await svc.UsageAsync(user, subscriptionId, date, ct)))
            .Produces<UsageResponse>().WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Staff billing endpoints (administrator role).</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (CreatePlanRequest request, BillingService svc, CancellationToken ct) =>
                {
                    var plan = await svc.CreatePlanAsync(request, ct);
                    return Results.Created($"api/plans/{plan.PlanId}", plan);
                })
            .Produces<PlanDto>(201).WithTags("AdminBillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
                [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (int planId, CurrencyPriceRequest request, BillingService svc, CancellationToken ct) =>
                    Results.Created($"api/plans/{planId}", await svc.AddCurrencyPriceAsync(planId, request, ct)))
            .Produces<CurrencyPriceResponse>(201).WithTags("AdminBillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
                [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (int subscriptionId, NextBillingDateRequest request, BillingService svc, CancellationToken ct) =>
                    Results.Ok(await svc.SetNextBillingDateAsync(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>().WithTags("AdminBillingEndpoints");
    }
}

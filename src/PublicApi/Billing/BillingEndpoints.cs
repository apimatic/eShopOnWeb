using System;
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

internal static class BillingEndpointHelpers
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>Runs a billing feature; a refusal becomes a 4xx/5xx with a reason in the project's ErrorDetails shape.</summary>
    public static async Task<IResult> Run<T>(Func<Task<T>> work, Func<T, IResult>? ok = null)
    {
        try
        {
            var result = await work();
            return ok != null ? ok(result) : Results.Ok(result);
        }
        catch (BillingException ex)
        {
            return Results.Json(new BlazorShared.Models.ErrorDetails { StatusCode = ex.Status, Message = ex.Message }, statusCode: ex.Status);
        }
    }
}

public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Scheme)] (BillingService svc, CancellationToken ct) =>
                BillingEndpointHelpers.Run(() => svc.ListPlans(ct)))
            .Produces<PlansResponse>().WithTags("BillingEndpoints");
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Scheme)] (SubscribeRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelpers.Run(() => svc.Subscribe(user.Identity?.Name, request, ct),
                    s => Results.Created($"api/subscriptions/{s.Id}", s)))
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
}

public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelpers.Run(() => svc.GetSubscription(user.Identity?.Name, subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class SubscriptionActionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelpers.Run(() => svc.Pause(user.Identity?.Name, subscriptionId, ct))).WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelpers.Run(() => svc.Resume(user.Identity?.Name, subscriptionId, ct))).WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelpers.Run(() => svc.Cancel(user.Identity?.Name, subscriptionId, ct))).WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Scheme)] (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelpers.Run(() => svc.Restart(user.Identity?.Name, subscriptionId, ct))).WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Scheme)] (int subscriptionId, SwitchRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelpers.Run(() => svc.Switch(user.Identity?.Name, subscriptionId, request, ct))).WithTags("BillingEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Scheme)] (int subscriptionId, string? date, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelpers.Run(() => svc.UsageForDay(user.Identity?.Name, subscriptionId, date, ct)))
            .Produces<UsageResponseDto>().WithTags("BillingEndpoints");
}

public class AdminPlanEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingEndpointHelpers.Admin, AuthenticationSchemes = BillingEndpointHelpers.Scheme)] (CreatePlanRequest request, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelpers.Run(() => svc.CreatePlan(request, ct), p => Results.Created($"api/admin/plans/{p.Id}", p)))
            .Produces<PlanDto>(201).WithTags("BillingAdminEndpoints");
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingEndpointHelpers.Admin, AuthenticationSchemes = BillingEndpointHelpers.Scheme)] (int planId, CurrencyPriceRequest request, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelpers.Run(() => svc.SetCurrencyPrice(planId, request, ct)))
            .Produces<CurrencyPricesResponseDto>().WithTags("BillingAdminEndpoints");
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingEndpointHelpers.Admin, AuthenticationSchemes = BillingEndpointHelpers.Scheme)] (int subscriptionId, NextBillingDateRequest request, BillingService svc, CancellationToken ct) =>
                BillingEndpointHelpers.Run(() => svc.SetNextBillingDate(subscriptionId, request, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingAdminEndpoints");
    }
}

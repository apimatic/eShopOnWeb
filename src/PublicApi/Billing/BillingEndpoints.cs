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

internal static class Auth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string Caller(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token carries no user name.");
        return name;
    }
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] async (BillingService svc, CancellationToken ct) =>
                    Results.Ok(await svc.ListPlans(ct)))
            .Produces<PlanListResponse>().WithTags("BillingEndpoints");
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                {
                    var dto = await svc.Subscribe(Auth.Caller(user), request?.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{dto.Id}", dto);
                })
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                    Results.Ok(await svc.Get(Auth.Caller(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class SubscriptionLifecycleEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc) =>
                    Results.Ok(await svc.Pause(Auth.Caller(user), subscriptionId)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc) =>
                    Results.Ok(await svc.Resume(Auth.Caller(user), subscriptionId)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc) =>
                    Results.Ok(await svc.Cancel(Auth.Caller(user), subscriptionId)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService svc) =>
                    Results.Ok(await svc.Restart(Auth.Caller(user), subscriptionId)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                    Results.Ok(await svc.Switch(Auth.Caller(user), subscriptionId, request?.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
                [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService svc, CancellationToken ct) =>
                    Results.Ok(await svc.Usage(Auth.Caller(user), subscriptionId, date, ct)))
            .Produces<UsageResponse>().WithTags("BillingEndpoints");
}

public class AdminBillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] async (CreatePlanRequest request, BillingService svc, CancellationToken ct) =>
                {
                    var plan = await svc.CreatePlan(request ?? new CreatePlanRequest(), ct);
                    return Results.Created($"api/plans", plan);
                })
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
                [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] async (int planId, CurrencyPriceRequest request, BillingService svc, CancellationToken ct) =>
                    Results.Ok(await svc.SetCurrencyPrice(planId, request ?? new CurrencyPriceRequest(), ct)))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
                [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, NextBillingDateRequest request, BillingService svc) =>
                    Results.Ok(await svc.SetNextBillingDate(subscriptionId, request?.Date)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

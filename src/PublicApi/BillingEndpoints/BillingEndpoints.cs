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

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? Price, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class BillingHttp
{
    public const string SHOPPER = "";   // any signed-in user
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;
    public const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string? User(ClaimsPrincipal p) => p.FindFirst(ClaimTypes.Name)?.Value;

    /// <summary>Runs the work and answers a failure with its 4xx/5xx status and a reason.</summary>
    public static async Task<IResult> Respond(ClaimsPrincipal principal, bool needsUser, Func<string, Task<IResult>> work)
    {
        var user = User(principal);
        if (needsUser && string.IsNullOrWhiteSpace(user))
            return Results.Json(new { message = "The token carries no user name." }, statusCode: 401);
        try { return await work(user ?? ""); }
        catch (BillingException ex) { return Results.Json(new { message = ex.Message }, statusCode: ex.Status); }
    }
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] (ClaimsPrincipal p, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Respond(p, true, async _ => Results.Ok(await svc.ListPlans(ct))))
            .Produces<PlanListDto>().WithTags("BillingEndpoints");
}

/// <summary>Subscribes the signed-in shopper to a plan (no card details)</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] (SubscribeRequest request, ClaimsPrincipal p, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Respond(p, true, async u =>
                {
                    var (sub, created) = await svc.Subscribe(u, request.PlanHandle ?? "", ct);
                    return created ? Results.Created($"api/subscriptions/{sub.Id}", sub) : Results.Ok(sub);
                }))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>Shows one of the shopper's subscriptions</summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] (int subscriptionId, ClaimsPrincipal p, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Respond(p, true, async u => Results.Ok(await svc.Get(u, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>Pauses a subscription</summary>
public class SubscriptionPauseEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] (int subscriptionId, ClaimsPrincipal p, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Respond(p, true, async u => Results.Ok(await svc.Pause(u, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>Resumes a paused subscription</summary>
public class SubscriptionResumeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] (int subscriptionId, ClaimsPrincipal p, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Respond(p, true, async u => Results.Ok(await svc.Resume(u, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>Cancels a subscription</summary>
public class SubscriptionCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] (int subscriptionId, ClaimsPrincipal p, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Respond(p, true, async u => Results.Ok(await svc.Cancel(u, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>Restarts a cancelled subscription</summary>
public class SubscriptionRestartEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] (int subscriptionId, ClaimsPrincipal p, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Respond(p, true, async u => Results.Ok(await svc.Restart(u, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>Switches a subscription to another plan</summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal p, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Respond(p, true, async u => Results.Ok(await svc.Switch(u, subscriptionId, request.PlanHandle ?? "", ct))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>Metered usage of a subscription on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] (int subscriptionId, string? date, ClaimsPrincipal p, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Respond(p, true, async u => Results.Ok(await svc.Usage(u, subscriptionId, date, ct))))
            .Produces<UsageDto>().WithTags("BillingEndpoints");
}

/// <summary>Staff: adds a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingHttp.ADMIN, AuthenticationSchemes = BillingHttp.SCHEME)] (CreatePlanRequest request, ClaimsPrincipal p, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Respond(p, false, async _ =>
                {
                    var (plan, created) = await svc.CreatePlan(request.Name, request.Price, request.Brand, ct);
                    return created ? Results.Created($"api/plans", plan) : Results.Ok(plan);
                }))
            .Produces<PlanDto>().WithTags("BillingEndpoints");
}

/// <summary>Staff: prices a plan in another currency</summary>
public class PlanCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingHttp.ADMIN, AuthenticationSchemes = BillingHttp.SCHEME)] (int planId, CurrencyPriceRequest request, ClaimsPrincipal p, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Respond(p, false, async _ => Results.Ok(await svc.SetCurrencyPrice(planId, request.Currency, request.Price, ct))))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
}

/// <summary>Staff: sets the date a subscriber is next billed</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingHttp.ADMIN, AuthenticationSchemes = BillingHttp.SCHEME)] (int subscriptionId, NextBillingDateRequest request, ClaimsPrincipal p, MaxioBillingService svc, CancellationToken ct) =>
                BillingHttp.Respond(p, false, async _ => Results.Ok(await svc.SetNextBillingDate(subscriptionId, request.Date, ct))))
            .Produces<NextBillingDto>().WithTags("BillingEndpoints");
}

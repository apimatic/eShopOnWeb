using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Runs one billing request on a time budget and turns refusals into a 4xx/5xx with a reason.</summary>
public static class BillingRun
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    public static async Task<IResult> Go(HttpContext http, bool write, Func<CancellationToken, Task<IResult>> work)
    {
        // a write runs on the budget alone, so a hang-up never cuts it after Maxio may have acted
        using var cts = write
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (BillingException ex)
        {
            return Results.Json(new { statusCode = ex.Status, message = ex.Message }, statusCode: ex.Status);
        }
    }

    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name;

    public static IResult? NoUser(string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? Results.Json(new { statusCode = 401, message = "The token carries no user name." }, statusCode: 401)
            : null;
}

public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (HttpContext http, BillingService svc) =>
                    BillingRun.Go(http, false, async ct => Results.Ok(await svc.ListPlans(ct))))
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (HttpContext http, ClaimsPrincipal user, SubscribeRequest request, BillingService svc) =>
                    BillingRun.Go(http, true, async ct =>
                    {
                        var name = BillingRun.UserName(user);
                        if (BillingRun.NoUser(name) is { } refused)
                        {
                            return refused;
                        }

                        var (sub, created) = await svc.Subscribe(name!, request, ct);
                        return created ? Results.Created($"api/subscriptions/{sub.Id}", sub) : Results.Ok(sub);
                    }))
            .Produces<SubscriptionDto>(201)
            .WithTags("BillingEndpoints");
    }
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (HttpContext http, ClaimsPrincipal user, int subscriptionId, BillingService svc) =>
                    BillingRun.Go(http, false, async ct =>
                        BillingRun.NoUser(BillingRun.UserName(user)) ??
                        Results.Ok(await svc.GetSubscription(subscriptionId, BillingRun.UserName(user)!, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>pause, resume, cancel and restart share one shape: an owned subscription moves to a state.</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (svc, id, user, ct) => svc.Pause(id, user, ct));
        Map(app, "resume", (svc, id, user, ct) => svc.Resume(id, user, ct));
        Map(app, "cancel", (svc, id, user, ct) => svc.Cancel(id, user, ct));
        Map(app, "restart", (svc, id, user, ct) => svc.Restart(id, user, ct));
    }

    private static void Map(IEndpointRouteBuilder app, string action,
        Func<BillingService, int, string, CancellationToken, Task<SubscriptionDto>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (HttpContext http, ClaimsPrincipal user, int subscriptionId, BillingService svc) =>
                    BillingRun.Go(http, true, async ct =>
                        BillingRun.NoUser(BillingRun.UserName(user)) ??
                        Results.Ok(await run(svc, subscriptionId, BillingRun.UserName(user)!, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (HttpContext http, ClaimsPrincipal user, int subscriptionId, SwitchPlanRequest request, BillingService svc) =>
                    BillingRun.Go(http, true, async ct =>
                        BillingRun.NoUser(BillingRun.UserName(user)) ??
                        Results.Ok(await svc.Switch(subscriptionId, BillingRun.UserName(user)!, request.PlanHandle, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class DailyUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (HttpContext http, ClaimsPrincipal user, int subscriptionId, [FromQuery] string? date, BillingService svc) =>
                    BillingRun.Go(http, false, async ct =>
                        BillingRun.NoUser(BillingRun.UserName(user)) ??
                        Results.Ok(await svc.UsageForDay(subscriptionId, BillingRun.UserName(user)!, date, ct))))
            .Produces<DailyUsageResponse>()
            .WithTags("BillingEndpoints");
    }
}

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (HttpContext http, CreatePlanRequest request, BillingService svc) =>
                    BillingRun.Go(http, true, async ct =>
                    {
                        var plan = await svc.CreatePlan(request, ct);
                        return Results.Created($"api/plans#{plan.Handle}", plan);
                    }))
            .Produces<PlanDto>(201)
            .WithTags("BillingEndpoints");
    }
}

public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (HttpContext http, int planId, CurrencyPriceRequest request, BillingService svc) =>
                    BillingRun.Go(http, true, async ct => Results.Ok(await svc.SetCurrencyPrice(planId, request, ct))))
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");
    }
}

public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                (HttpContext http, int subscriptionId, NextBillingDateRequest request, BillingService svc) =>
                    BillingRun.Go(http, true, async ct => Results.Ok(await svc.SetNextBillingDate(subscriptionId, request.Date, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

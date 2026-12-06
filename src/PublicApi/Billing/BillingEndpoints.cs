using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Shared plumbing: identity from the JWT, the whole-request time budget, and refusals as 4xx + reason.</summary>
internal static class BillingHttp
{
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The whole request, every Maxio call included, gets one minute.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    public static async Task<IResult> Run(HttpContext http, Func<CancellationToken, Task<IResult>> action)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await action(cts.Token);
        }
        catch (BillingException e)
        {
            return Reason(e.Status, e.Reason);
        }
        catch (DuplicateException e)
        {
            return Reason(StatusCodes.Status409Conflict, e.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Reason(StatusCodes.Status504GatewayTimeout, "The billing system did not answer within the time allowed.");
        }
    }

    public static IResult Reason(int status, string reason) => Results.Json(new { reason }, statusCode: status);

    public static string? User(ClaimsPrincipal principal) => principal.Identity?.Name;
}

/// <summary>Lists the plans the shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingHttp.Jwt)] (HttpContext http, BillingService billing) =>
                BillingHttp.Run(http, async ct => Results.Ok(await billing.ListPlans(ct))))
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingHttp.Jwt)] (HttpContext http, ClaimsPrincipal user, SubscribeRequest request, BillingService billing) =>
                BillingHttp.Run(http, async ct =>
                {
                    var sub = await billing.Subscribe(BillingHttp.User(user)!, request.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{sub.Id}", sub);
                }))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingHttp.Jwt)] (HttpContext http, ClaimsPrincipal user, int subscriptionId, BillingService billing) =>
                BillingHttp.Run(http, async ct => Results.Ok(await billing.GetSubscription(BillingHttp.User(user)!, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionActionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, u, id, ct) => b.Pause(u, id, ct));
        Map(app, "resume", (b, u, id, ct) => b.Resume(u, id, ct));
        Map(app, "cancel", (b, u, id, ct) => b.Cancel(u, id, ct));
        Map(app, "restart", (b, u, id, ct) => b.Restart(u, id, ct));

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingHttp.Jwt)] (HttpContext http, ClaimsPrincipal user, int subscriptionId, SwitchPlanRequest request, BillingService billing) =>
                BillingHttp.Run(http, async ct => Results.Ok(await billing.Switch(BillingHttp.User(user)!, subscriptionId, request.PlanHandle, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    private static void Map(IEndpointRouteBuilder app, string action, Func<BillingService, string, int, CancellationToken, Task<SubscriptionDto>> handler)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{action}",
            [Authorize(AuthenticationSchemes = BillingHttp.Jwt)] (HttpContext http, ClaimsPrincipal user, int subscriptionId, BillingService billing) =>
                BillingHttp.Run(http, async ct => Results.Ok(await handler(billing, BillingHttp.User(user)!, subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingHttp.Jwt)] (HttpContext http, ClaimsPrincipal user, int subscriptionId, string? date, BillingService billing) =>
                BillingHttp.Run(http, async ct => Results.Ok(await billing.GetUsage(BillingHttp.User(user)!, subscriptionId, date, ct))))
            .Produces<UsageResponse>()
            .WithTags("BillingEndpoints");
    }
}

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingHttp.Admin, AuthenticationSchemes = BillingHttp.Jwt)] (HttpContext http, CreatePlanRequest request, BillingService billing) =>
                BillingHttp.Run(http, async ct =>
                {
                    var plan = await billing.CreatePlan(request, ct);
                    return Results.Created($"api/plans/{plan.Id}", plan);
                }))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("BillingAdminEndpoints");
    }
}

public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingHttp.Admin, AuthenticationSchemes = BillingHttp.Jwt)] (HttpContext http, int planId, CurrencyPriceRequest request, BillingService billing) =>
                BillingHttp.Run(http, async ct => Results.Ok(await billing.SetCurrencyPrice(planId, request, ct))))
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingAdminEndpoints");
    }
}

public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingHttp.Admin, AuthenticationSchemes = BillingHttp.Jwt)] (HttpContext http, int subscriptionId, NextBillingDateRequest request, BillingService billing) =>
                BillingHttp.Run(http, async ct => Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.NextBillingDate, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingAdminEndpoints");
    }
}

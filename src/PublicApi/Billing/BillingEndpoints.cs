using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class BillingHttp
{
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT's name claim, never from the request.</summary>
    public static string UserName(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token carries no user name.");
        return name;
    }
}

/// <summary>List the plans a shopper can subscribe to</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] async (BillingService svc, HttpContext http) =>
                Results.Ok(await svc.RunAsync(http.RequestAborted, () => svc.ListPlans())))
            .Produces<PlanListDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribe the signed-in shopper to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] async (SubscribeRequest request, BillingService svc, HttpContext http) =>
            {
                var dto = await svc.RunAsync(http.RequestAborted, () => svc.Subscribe(BillingHttp.UserName(http.User), request.PlanHandle));
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            })
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
    }
}

/// <summary>Show one of the shopper's subscriptions</summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] async (int subscriptionId, BillingService svc, HttpContext http) =>
                Results.Ok(await svc.RunAsync(http.RequestAborted, () => svc.GetSubscription(BillingHttp.UserName(http.User), subscriptionId))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel and restart a subscription</summary>
public class SubscriptionStatusEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (s, u, id) => s.Pause(u, id));
        Map(app, "resume", (s, u, id) => s.Resume(u, id));
        Map(app, "cancel", (s, u, id) => s.Cancel(u, id));
        Map(app, "restart", (s, u, id) => s.Restart(u, id));
    }

    private static void Map(IEndpointRouteBuilder app, string action, Func<BillingService, string, int, Task<SubscriptionDto>> op)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId}}/{action}",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] async (int subscriptionId, BillingService svc, HttpContext http) =>
                Results.Ok(await svc.RunAsync(http.RequestAborted, () => op(svc, BillingHttp.UserName(http.User), subscriptionId))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Switch a subscription to another plan</summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] async (int subscriptionId, SwitchPlanRequest request, BillingService svc, HttpContext http) =>
                Results.Ok(await svc.RunAsync(http.RequestAborted, () => svc.Switch(BillingHttp.UserName(http.User), subscriptionId, request.PlanHandle))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage of a subscription on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = BillingHttp.SCHEME)] async (int subscriptionId, string? date, BillingService svc, HttpContext http) =>
                Results.Ok(await svc.RunAsync(http.RequestAborted, () => svc.Usage(BillingHttp.UserName(http.User), subscriptionId, date))))
            .Produces<UsageDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: add a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingHttp.SCHEME)]
            async (CreatePlanRequest request, BillingService svc, HttpContext http) =>
            {
                var dto = await svc.RunAsync(http.RequestAborted, () => svc.CreatePlan(request.Name, request.MonthlyPrice, request.Brand, request.BrandId));
                return Results.Created("api/plans", dto);
            })
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: price a plan in another currency</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingHttp.SCHEME)]
            async (int planId, CurrencyPriceRequest request, BillingService svc, HttpContext http) =>
                Results.Ok(await svc.RunAsync(http.RequestAborted, () => svc.SetCurrencyPrice(planId, request.Currency, request.Price))))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: set the date a subscriber is next billed</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingHttp.SCHEME)]
            async (int subscriptionId, NextBillingDateRequest request, BillingService svc, HttpContext http) =>
                Results.Ok(await svc.RunAsync(http.RequestAborted, () => svc.SetNextBillingDate(subscriptionId, request.Date))))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

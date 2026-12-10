using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class BillingAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
}

/// <summary>List the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (MaxioBilling billing, HttpContext http) =>
                Results.Ok(await billing.ListPlans(http.RequestAborted)))
            .Produces<PlanListDto>().WithTags("BillingEndpoints");
}

/// <summary>Subscribe the caller to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (SubscribeRequest request, MaxioBilling billing, HttpContext http) =>
            {
                var sub = await billing.Subscribe(BillingAuth.UserName(http.User), request.PlanHandle, http.RequestAborted);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            })
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
}

/// <summary>One of the caller's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, MaxioBilling billing, HttpContext http) =>
                Results.Ok(await billing.GetSubscription(BillingAuth.UserName(http.User), subscriptionId, http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, MaxioBilling billing, HttpContext http) =>
                Results.Ok(await billing.Pause(BillingAuth.UserName(http.User), subscriptionId, http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, MaxioBilling billing, HttpContext http) =>
                Results.Ok(await billing.Resume(BillingAuth.UserName(http.User), subscriptionId, http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, MaxioBilling billing, HttpContext http) =>
                Results.Ok(await billing.Cancel(BillingAuth.UserName(http.User), subscriptionId, http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, MaxioBilling billing, HttpContext http) =>
                Results.Ok(await billing.Restart(BillingAuth.UserName(http.User), subscriptionId, http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, SwitchPlanRequest request, MaxioBilling billing, HttpContext http) =>
                Results.Ok(await billing.Switch(BillingAuth.UserName(http.User), subscriptionId, request.PlanHandle, http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
}

/// <summary>Metered usage on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, string? date, MaxioBilling billing, HttpContext http) =>
                Results.Ok(await billing.Usage(BillingAuth.UserName(http.User), subscriptionId, date, http.RequestAborted)))
            .Produces<UsageDto>().WithTags("BillingEndpoints");
}

/// <summary>Staff: add a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Scheme)] async (CreatePlanRequest request, MaxioBilling billing, HttpContext http) =>
            {
                var plan = await billing.CreatePlan(request.Name, request.MonthlyPrice, request.Brand, http.RequestAborted);
                return Results.Created("api/plans", plan);
            })
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");
}

/// <summary>Staff: price a plan in another currency</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Scheme)] async (int planId, CurrencyPriceRequest request, MaxioBilling billing, HttpContext http) =>
                Results.Ok(await billing.AddCurrencyPrice(planId, request.Currency, request.Price, http.RequestAborted)))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");
}

/// <summary>Staff: set the next billing date</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, NextBillingDateRequest request, MaxioBilling billing, HttpContext http) =>
                Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, http.RequestAborted)))
            .Produces<NextBillingDateDto>().WithTags("BillingEndpoints");
}

using System.Security.Claims;
using System.Threading;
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

internal static class BillingAuth
{
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity: the JWT's name claim.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name)
        ?? throw new BillingException(401, "The token carries no user name.");
}

/// <summary>GET /api/plans — plans a shopper can subscribe to.</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (MaxioBillingService billing, HttpContext http) =>
            {
                var (plans, truncated) = await billing.ListPlansAsync(http.RequestAborted);
                return Results.Ok(new { plans, truncated });
            }).WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions — subscribe the caller to a plan without card details.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (SubscribeRequest request, MaxioBillingService billing, ClaimsPrincipal user) =>
            {
                var subscription = await billing.SubscribeAsync(BillingAuth.UserName(user), request.PlanHandle);
                return Results.Ok(subscription);
            }).WithTags("BillingEndpoints");
    }
}

/// <summary>GET /api/subscriptions/{subscriptionId} — one of the caller's subscriptions, with `paid`.</summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, MaxioBillingService billing, ClaimsPrincipal user, HttpContext http) =>
                Results.Ok(await billing.GetAsync(BillingAuth.UserName(user), subscriptionId, http.RequestAborted)))
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionPauseEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, MaxioBillingService billing, ClaimsPrincipal user) =>
                Results.Ok(await billing.PauseAsync(BillingAuth.UserName(user), subscriptionId)))
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionResumeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, MaxioBillingService billing, ClaimsPrincipal user) =>
                Results.Ok(await billing.ResumeAsync(BillingAuth.UserName(user), subscriptionId)))
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, MaxioBillingService billing, ClaimsPrincipal user) =>
                Results.Ok(await billing.CancelAsync(BillingAuth.UserName(user), subscriptionId)))
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionRestartEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, MaxioBillingService billing, ClaimsPrincipal user) =>
                Results.Ok(await billing.RestartAsync(BillingAuth.UserName(user), subscriptionId)))
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, SwitchPlanRequest request, MaxioBillingService billing, ClaimsPrincipal user) =>
                Results.Ok(await billing.SwitchAsync(BillingAuth.UserName(user), subscriptionId, request.PlanHandle)))
            .WithTags("BillingEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, string? date, MaxioBillingService billing, ClaimsPrincipal user, HttpContext http) =>
                Results.Ok(await billing.UsageAsync(BillingAuth.UserName(user), subscriptionId, date, http.RequestAborted)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/admin/plans — staff add a plan (name, monthly price, brand).</summary>
public class AdminCreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Scheme)] async (CreatePlanRequest request, MaxioBillingService billing) =>
            {
                var plan = await billing.CreatePlanAsync(request.Name, request.MonthlyPrice, request.Brand, request.BrandId);
                return Results.Created($"api/plans", plan);
            }).WithTags("BillingEndpoints");
    }
}

public class AdminCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Scheme)] async (int planId, CurrencyPriceRequest request, MaxioBillingService billing) =>
                Results.Ok(await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price)))
            .WithTags("BillingEndpoints");
    }
}

public class AdminNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing) =>
                Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date)))
            .WithTags("BillingEndpoints");
    }
}

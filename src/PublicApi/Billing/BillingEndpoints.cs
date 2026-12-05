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

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class BillingAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes only from the JWT (its Name claim).</summary>
    public static string UserName(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token carries no user name.");
        return name;
    }
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (MaxioBillingService billing, CancellationToken ct) =>
            {
                var catalog = await billing.GetPlanCatalogAsync(ct);
                return Results.Ok(new { plans = catalog.Plans, truncated = catalog.Truncated });
            }).WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan, with no card details</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
            {
                var view = await billing.SubscribeAsync(BillingAuth.UserName(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{view.Id}", view);
            }).WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (string subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.GetSubscriptionAsync(BillingAuth.UserName(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel and restart a subscription</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (string subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.PauseAsync(BillingAuth.UserName(user), subscriptionId, ct))).WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (string subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ResumeAsync(BillingAuth.UserName(user), subscriptionId, ct))).WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (string subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.CancelAsync(BillingAuth.UserName(user), subscriptionId, ct))).WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (string subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.RestartAsync(BillingAuth.UserName(user), subscriptionId, ct))).WithTags("BillingEndpoints");
    }
}

/// <summary>Switches a subscription to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (string subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SwitchAsync(BillingAuth.UserName(user), subscriptionId, request.PlanHandle, ct))).WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage on one day</summary>
public class UsageForDayEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (string subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.GetUsageAsync(BillingAuth.UserName(user), subscriptionId, date, ct))).WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: add a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingAuth.Scheme)] async (CreatePlanRequest request, MaxioBillingService billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlanAsync(request.Name, request.MonthlyPrice, request.Brand, request.BrandId, ct);
                return Results.Created("api/plans", plan);
            }).WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: price a plan in another currency</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingAuth.Scheme)] async (string planId, CurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct))).WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: set the date a subscriber is next billed</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingAuth.Scheme)] async (string subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct))).WithTags("BillingEndpoints");
    }
}

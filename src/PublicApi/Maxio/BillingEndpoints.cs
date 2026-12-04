using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

// Shopper endpoints: the caller's identity comes from the JWT (never from the request).
// Staff endpoints: the administrator role the project already uses.

internal static class BillingAuth
{
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name)
        ?? throw new BillingException(401, "The token does not identify a user.");
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlansAsync(ct)))
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan (no card details)</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
            {
                var (subscription, created) = await billing.SubscribeAsync(request, BillingAuth.UserName(user), ct);
                return created
                    ? Results.Created($"api/subscriptions/{subscription.Id}", subscription)
                    : Results.Ok(subscription);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the caller's subscriptions, with whether anything is still owed</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.GetSubscriptionAsync(subscriptionId, BillingAuth.UserName(user), ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pauses a subscription</summary>
public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.PauseAsync(subscriptionId, BillingAuth.UserName(user), ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Resumes a paused subscription</summary>
public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.ResumeAsync(subscriptionId, BillingAuth.UserName(user), ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Cancels a subscription</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.CancelAsync(subscriptionId, BillingAuth.UserName(user), ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Restarts a cancelled subscription</summary>
public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.RestartAsync(subscriptionId, BillingAuth.UserName(user), ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Switches a subscription (in any state) to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.SwitchPlanAsync(subscriptionId, request, BillingAuth.UserName(user), ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage of a subscription on one day</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.GetUsageAsync(subscriptionId, date, BillingAuth.UserName(user), ct)))
            .Produces<UsageDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: adds a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingAuth.Admins, AuthenticationSchemes = BillingAuth.Scheme)] async (CreatePlanRequest request, IReadRepository<CatalogBrand> brands, MaxioBilling billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlanAsync(request, brands, ct);
                return Results.Created($"api/plans#{plan.Handle}", plan);
            })
            .Produces<PlanDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: prices a plan in another currency</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BillingAuth.Admins, AuthenticationSchemes = BillingAuth.Scheme)] async (int planId, CurrencyPriceRequest request, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.AddCurrencyPriceAsync(planId, request, ct)))
            .Produces<PlanCurrencyPricesDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: sets the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BillingAuth.Admins, AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, NextBillingDateRequest request, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

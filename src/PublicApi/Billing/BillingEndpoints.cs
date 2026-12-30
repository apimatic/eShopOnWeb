using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

// Shoppers: any signed-in caller. The caller is the JWT name. Staff: the administrator role.

public record PlanHandleRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal Price);
public record NextBillingDateRequest(string? Date);

internal static class Caller
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string Name(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } n ? n : throw new BillingException(401, "The token carries no user name.");
}

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlansAsync(ct)))
            .Produces<PlanListResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the caller to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (PlanHandleRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var (sub, created) = await billing.SubscribeAsync(Caller.Name(user), request.PlanHandle ?? "", ct);
                return created ? Results.Created($"api/subscriptions/{sub.Id}", sub) : Results.Ok(sub);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the caller's subscriptions</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.GetAsync(Caller.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pauses and resumes a subscription</summary>
public class PauseResumeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.PauseAsync(Caller.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ResumeAsync(Caller.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Cancels and restarts a subscription</summary>
public class CancelRestartEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.CancelAsync(Caller.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.RestartAsync(Caller.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Switches a subscription to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SwitchAsync(Caller.Name(user), subscriptionId, request.PlanHandle ?? "", ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage of a subscription on one day</summary>
public class UsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.UsageAsync(Caller.Name(user), subscriptionId, date, ct)))
            .Produces<UsageResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff add a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Jwt)] async (CreatePlanRequest request, IReadRepository<CatalogBrand> brands, BillingService billing, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "brand is required.");
                var all = await brands.ListAsync(ct);
                var brand = all.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? (int.TryParse(request.Brand, out var id) ? all.FirstOrDefault(b => b.Id == id) : null);
                if (brand == null)
                    throw new BillingException(400, $"'{request.Brand}' is not a brand in the catalog. Brands: {string.Join(", ", all.Select(b => b.Brand))}.");

                var plan = await billing.CreatePlanAsync(request.Name ?? "", request.MonthlyPrice, brand.Brand, ct);
                return Results.Created($"api/plans", plan);
            })
            .Produces<PlanDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff price a plan in another currency</summary>
public class CurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Jwt)] async (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPriceAsync(planId, request.Currency ?? "", request.Price, ct)))
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff set the date a subscriber is next billed</summary>
public class NextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Jwt)] async (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

internal static class Auth
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The shopper's identity is the user name carried in the JWT.</summary>
    public static string Shopper(ClaimsPrincipal user) =>
        (user.Identity?.Name ?? user.FindFirst(ClaimTypes.Name)?.Value
            ?? throw new BillingException(401, "The token carries no user name.")).Trim().ToLowerInvariant();
}

/// <summary>GET /api/plans</summary>
public class PlansListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Auth.Jwt)] async (BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlans(ct)))
           .Produces<PlansResponse>().WithTags("SubscriptionEndpoints");
}

/// <summary>POST /api/subscriptions</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Auth.Jwt)] async (SubscribeRequest request, ClaimsPrincipal user,
                UserManager<ApplicationUser> users, BillingService billing, CancellationToken ct) =>
            {
                var shopper = Auth.Shopper(user);
                var email = (await users.FindByNameAsync(user.Identity!.Name!))?.Email;
                if (string.IsNullOrWhiteSpace(email)) email = shopper.Contains('@') ? shopper : shopper + "@example.com";
                var (sub, created) = await billing.Subscribe(shopper, email, request.PlanHandle, ct);
                return created ? Results.Created($"api/subscriptions/{sub.Id}", sub) : Results.Ok(sub);
            })
           .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");
}

/// <summary>GET /api/subscriptions/{id}, usage, and the status changes.</summary>
public class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Auth.Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Get(Auth.Shopper(user), subscriptionId, ct)))
           .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Auth.Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Pause(Auth.Shopper(user), subscriptionId, ct)))
           .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Auth.Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Resume(Auth.Shopper(user), subscriptionId, ct)))
           .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Auth.Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Cancel(Auth.Shopper(user), subscriptionId, ct)))
           .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Auth.Jwt)] async (int subscriptionId, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Restart(Auth.Shopper(user), subscriptionId, ct)))
           .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Auth.Jwt)] async (int subscriptionId, SwitchRequest request, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Switch(Auth.Shopper(user), subscriptionId, request.PlanHandle, ct)))
           .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Auth.Jwt)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Usage(Auth.Shopper(user), subscriptionId, date, ct)))
           .Produces<UsageResponse>().WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Staff: POST /api/admin/plans, currency prices, next billing date.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Jwt)] async (CreatePlanRequest request,
                IReadRepository<CatalogBrand> brands, BillingService b, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.Brand))
                    throw new BillingException(400, "Brand is required.");
                var all = await brands.ListAsync(ct);
                var brand = all.Find(x => string.Equals(x.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new BillingException(400, $"Unknown brand '{request.Brand}'; it must be one of the catalog brands.");
                var (plan, created) = await b.CreatePlan(request.Name, request.MonthlyPrice, brand.Brand, ct);
                return created ? Results.Created($"api/plans", plan) : Results.Ok(plan);
            })
           .Produces<PlanDto>().WithTags("SubscriptionAdminEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Jwt)] async (int planId, CurrencyPriceRequest request, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.SetCurrencyPrice(planId, request.Currency, request.Price, ct)))
           .Produces<CurrencyPriceDto>().WithTags("SubscriptionAdminEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Auth.Admin, AuthenticationSchemes = Auth.Jwt)] async (int subscriptionId, NextBillingDateRequest request, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.SetNextBillingDate(subscriptionId, request.Date, ct)))
           .Produces<NextBillingDateDto>().WithTags("SubscriptionAdminEndpoints");
    }
}

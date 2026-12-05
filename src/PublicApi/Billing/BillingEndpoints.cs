using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

// Shoppers: any valid JWT. Staff: the Administrators role. The caller is always the JWT's name claim.
internal static class Auth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public static string? Name(ClaimsPrincipal user) => user.Identity?.Name;
}

/// <summary>GET /api/plans: the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.ListPlans(ct)))
            .Produces<ListPlansResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions: subscribe the caller to a plan (no card details).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var sub = await billing.Subscribe(Auth.Name(user), request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            })
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
    }
}

/// <summary>GET /api/subscriptions/{id}, its shopper actions and its usage.</summary>
public class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Get(Auth.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Pause(Auth.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Resume(Auth.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Cancel(Auth.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Restart(Auth.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.Switch(Auth.Name(user), subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.UsageForDay(Auth.Name(user), subscriptionId, date, ct)))
            .Produces<UsageResponse>().WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: /api/admin/plans, currency prices and next billing date.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Auth.Admins, AuthenticationSchemes = Auth.Scheme)] async (CreatePlanRequest request, BillingService b, CancellationToken ct) =>
            {
                var plan = await b.CreatePlan(request, ct);
                return Results.Created("api/plans", plan);
            })
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");

        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = Auth.Admins, AuthenticationSchemes = Auth.Scheme)] async (int planId, CurrencyPriceRequest request, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.SetCurrencyPrice(planId, request, ct)))
            .Produces<CurrencyPriceDto>().WithTags("BillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = Auth.Admins, AuthenticationSchemes = Auth.Scheme)] async (int subscriptionId, NextBillingDateRequest request, BillingService b, CancellationToken ct) =>
                Results.Ok(await b.SetNextBillingDate(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

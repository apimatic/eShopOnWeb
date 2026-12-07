using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal static class BillingAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string AdminRole = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string? UserName(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value;
}

/// <summary>GET /api/plans - the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)]
                async (BillingService billing, CancellationToken ct) => Results.Ok(await billing.ListPlansAsync(ct)))
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions - subscribe the caller to a plan.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)]
                async (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                {
                    var subscription = await billing.SubscribeAsync(BillingAuth.UserName(user), request.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{subscription.Id}", subscription);
                })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>GET /api/subscriptions/{subscriptionId}</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)]
                async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.GetSubscriptionAsync(BillingAuth.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/pause|resume|cancel|restart</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)]
                async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.PauseAsync(BillingAuth.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/resume",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)]
                async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.ResumeAsync(BillingAuth.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)]
                async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.CancelAsync(BillingAuth.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/restart",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)]
                async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.RestartAsync(BillingAuth.UserName(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/switch</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)]
                async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.SwitchPlanAsync(BillingAuth.UserName(user), subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>GET /api/subscriptions/{subscriptionId}/usage?date=YYYY-MM-DD</summary>
public class GetUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
                [Authorize(AuthenticationSchemes = BillingAuth.Scheme)]
                async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.GetUsageAsync(BillingAuth.UserName(user), subscriptionId, date, ct)))
            .Produces<UsageResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/admin/plans</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = BillingAuth.AdminRole, AuthenticationSchemes = BillingAuth.Scheme)]
                async (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
                {
                    var plan = await billing.CreatePlanAsync(request, ct);
                    return Results.Created("api/plans", plan);
                })
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>POST /api/admin/plans/{planId}/currency-prices</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
                [Authorize(Roles = BillingAuth.AdminRole, AuthenticationSchemes = BillingAuth.Scheme)]
                async (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.SetCurrencyPriceAsync(planId, request, ct)))
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>PUT /api/admin/subscriptions/{subscriptionId}/next-billing-date</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
                [Authorize(Roles = BillingAuth.AdminRole, AuthenticationSchemes = BillingAuth.Scheme)]
                async (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                    Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

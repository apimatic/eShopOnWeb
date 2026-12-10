using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

// Shopper endpoints require a signed-in user (JWT); the caller's identity is the JWT name claim.
// Staff endpoints require the Administrators role. Every refusal is a 4xx result with a reason, never a thrown 500.

internal static class Auth
{
    public const string SHOPPER = JwtBearerDefaults.AuthenticationScheme;
    public const string ADMIN_ROLE = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
}

/// <summary>GET /api/plans</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Auth.SHOPPER)] async (MaxioBillingService svc, CancellationToken ct) =>
                await HandleAsync(svc, ct))
            .Produces<PlansResponse>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(MaxioBillingService svc, CancellationToken ct) => svc.Run(c => svc.ListPlans(c), ct);
}

/// <summary>POST /api/subscriptions</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Auth.SHOPPER)] async (SubscribeRequest request, MaxioBillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await HandleAsync(request, svc, user, ct))
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, MaxioBillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
        svc.Run(c => svc.Subscribe(MaxioBillingService.CallerName(user), request.PlanHandle, c), ct);
}

/// <summary>GET /api/subscriptions/{subscriptionId}</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = Auth.SHOPPER)] async (int subscriptionId, MaxioBillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await HandleAsync(subscriptionId, svc, user, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int id, MaxioBillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
        svc.Run(c => svc.GetSubscription(MaxioBillingService.CallerName(user), id, c), ct);
}

/// <summary>POST /api/subscriptions/{subscriptionId}/pause</summary>
public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = Auth.SHOPPER)] async (int subscriptionId, MaxioBillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await HandleAsync(subscriptionId, svc, user, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int id, MaxioBillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
        svc.Run(c => svc.Pause(MaxioBillingService.CallerName(user), id, c), ct);
}

/// <summary>POST /api/subscriptions/{subscriptionId}/resume</summary>
public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = Auth.SHOPPER)] async (int subscriptionId, MaxioBillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await HandleAsync(subscriptionId, svc, user, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int id, MaxioBillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
        svc.Run(c => svc.Resume(MaxioBillingService.CallerName(user), id, c), ct);
}

/// <summary>POST /api/subscriptions/{subscriptionId}/cancel</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = Auth.SHOPPER)] async (int subscriptionId, MaxioBillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await HandleAsync(subscriptionId, svc, user, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int id, MaxioBillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
        svc.Run(c => svc.Cancel(MaxioBillingService.CallerName(user), id, c), ct);
}

/// <summary>POST /api/subscriptions/{subscriptionId}/restart</summary>
public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = Auth.SHOPPER)] async (int subscriptionId, MaxioBillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await HandleAsync(subscriptionId, svc, user, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int id, MaxioBillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
        svc.Run(c => svc.Restart(MaxioBillingService.CallerName(user), id, c), ct);
}

/// <summary>POST /api/subscriptions/{subscriptionId}/switch</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = Auth.SHOPPER)] async (int subscriptionId, SubscribeRequest request, MaxioBillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await HandleAsync(subscriptionId, request, svc, user, ct))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int id, SubscribeRequest request, MaxioBillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
        svc.Run(c => svc.Switch(MaxioBillingService.CallerName(user), id, request.PlanHandle, c), ct);
}

/// <summary>GET /api/subscriptions/{subscriptionId}/usage?date=YYYY-MM-DD</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = Auth.SHOPPER)] async (int subscriptionId, string? date, MaxioBillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await HandleAsync(subscriptionId, date, svc, user, ct))
            .Produces<UsageResponse>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int id, string? date, MaxioBillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
        svc.Run(c => svc.Usage(MaxioBillingService.CallerName(user), id, date, c), ct);
}

/// <summary>POST /api/admin/plans</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Auth.ADMIN_ROLE, AuthenticationSchemes = Auth.SHOPPER)] async (CreatePlanRequest request, MaxioBillingService svc, CancellationToken ct) =>
                await HandleAsync(request, svc, ct))
            .Produces<PlanDto>(201).WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(CreatePlanRequest request, MaxioBillingService svc, CancellationToken ct) =>
        svc.Run(c => svc.CreatePlan(request, c), ct);
}

/// <summary>POST /api/admin/plans/{planId}/currency-prices</summary>
public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = Auth.ADMIN_ROLE, AuthenticationSchemes = Auth.SHOPPER)] async (int planId, CurrencyPriceRequest request, MaxioBillingService svc, CancellationToken ct) =>
                await HandleAsync(planId, request, svc, ct))
            .Produces<CurrencyPriceDto>(201).WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int planId, CurrencyPriceRequest request, MaxioBillingService svc, CancellationToken ct) =>
        svc.Run(c => svc.AddCurrencyPrice(planId, request, c), ct);
}

/// <summary>PUT /api/admin/subscriptions/{subscriptionId}/next-billing-date</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = Auth.ADMIN_ROLE, AuthenticationSchemes = Auth.SHOPPER)] async (int subscriptionId, NextBillingDateRequest request, MaxioBillingService svc, CancellationToken ct) =>
                await HandleAsync(subscriptionId, request, svc, ct))
            .Produces<NextBillingDto>().WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int id, NextBillingDateRequest request, MaxioBillingService svc, CancellationToken ct) =>
        svc.Run(c => svc.SetNextBillingDate(id, request.Date, c), ct);
}

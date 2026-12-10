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

// Shopper endpoints require any signed-in user; staff endpoints require the Administrators role.
// The caller's identity comes only from the JWT name claim.
internal static class BillingAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
}

/// <summary>GET /api/plans: plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (BillingService svc, CancellationToken ct) => await HandleAsync(svc, ct))
            .WithTags("BillingEndpoints");

    private static Task<IResult> HandleAsync(BillingService svc, CancellationToken ct) => svc.Run(t => svc.ListPlans(t), ct);
}

/// <summary>POST /api/subscriptions: subscribe to a plan, no card details.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (SubscribeRequest request, BillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await Handle(request, svc, user, ct))
            .WithTags("BillingEndpoints");

    private static Task<IResult> Handle(SubscribeRequest request, BillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
        svc.Run(t => svc.Subscribe(request.PlanHandle, BillingService.RequireUser(user), t), ct);
}

/// <summary>GET /api/subscriptions/{subscriptionId}</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, BillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await svc.Run(t => svc.GetSubscription(subscriptionId, BillingService.RequireUser(user), t), ct))
            .WithTags("BillingEndpoints");

}

/// <summary>POST /api/subscriptions/{subscriptionId}/pause</summary>
public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, BillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await svc.Run(t => svc.Pause(subscriptionId, BillingService.RequireUser(user), t), ct))
            .WithTags("BillingEndpoints");

}

/// <summary>POST /api/subscriptions/{subscriptionId}/resume</summary>
public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, BillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await svc.Run(t => svc.Resume(subscriptionId, BillingService.RequireUser(user), t), ct))
            .WithTags("BillingEndpoints");

}

/// <summary>POST /api/subscriptions/{subscriptionId}/cancel</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, BillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await svc.Run(t => svc.Cancel(subscriptionId, BillingService.RequireUser(user), t), ct))
            .WithTags("BillingEndpoints");

}

/// <summary>POST /api/subscriptions/{subscriptionId}/restart</summary>
public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, BillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await svc.Run(t => svc.Restart(subscriptionId, BillingService.RequireUser(user), t), ct))
            .WithTags("BillingEndpoints");

}

/// <summary>POST /api/subscriptions/{subscriptionId}/switch</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, SwitchPlanRequest request, BillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await svc.Run(t => svc.Switch(subscriptionId, request.PlanHandle, BillingService.RequireUser(user), t), ct))
            .WithTags("BillingEndpoints");

}

/// <summary>GET /api/subscriptions/{subscriptionId}/usage?date=YYYY-MM-DD</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, string? date, BillingService svc, ClaimsPrincipal user, CancellationToken ct) =>
                await svc.Run(t => svc.Usage(subscriptionId, date, BillingService.RequireUser(user), t), ct))
            .WithTags("BillingEndpoints");

}

/// <summary>POST /api/admin/plans (Administrators)</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Scheme)] async (CreatePlanRequest request, BillingService svc, CancellationToken ct) =>
                await svc.Run(t => svc.CreatePlan(request, t), ct))
            .WithTags("BillingEndpoints");

}

/// <summary>POST /api/admin/plans/{planId}/currency-prices (Administrators)</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Scheme)] async (int planId, CurrencyPriceRequest request, BillingService svc, CancellationToken ct) =>
                await svc.Run(t => svc.AddCurrencyPrice(planId, request, t), ct))
            .WithTags("BillingEndpoints");

}

/// <summary>PUT /api/admin/subscriptions/{subscriptionId}/next-billing-date (Administrators)</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BillingAuth.Admin, AuthenticationSchemes = BillingAuth.Scheme)] async (int subscriptionId, NextBillingDateRequest request, BillingService svc, CancellationToken ct) =>
                await svc.Run(t => svc.SetNextBillingDate(subscriptionId, request.Date, t), ct))
            .WithTags("BillingEndpoints");

}

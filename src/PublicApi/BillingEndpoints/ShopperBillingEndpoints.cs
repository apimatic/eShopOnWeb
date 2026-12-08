using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanHandleRequest(string? PlanHandle);

internal static class BillingAuth
{
    /// <summary>The caller's identity comes only from the JWT.</summary>
    public static string? UserName(HttpContext ctx) => ctx.User.FindFirstValue(ClaimTypes.Name);
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (MaxioBillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.ListPlans(ctx.RequestAborted)))
            .Produces<PlanListDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan (no card details).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (PlanHandleRequest request, MaxioBillingService billing, HttpContext ctx) =>
            {
                var dto = await billing.Subscribe(BillingAuth.UserName(ctx), request.PlanHandle, ctx.RequestAborted);
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            })
            .Produces<SubscriptionDto>(201).WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions, including whether anything is owed.</summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, MaxioBillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.GetSubscription(BillingAuth.UserName(ctx), subscriptionId, ctx.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel, restart.</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, MaxioBillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.Pause(BillingAuth.UserName(ctx), subscriptionId, ctx.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, MaxioBillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.Resume(BillingAuth.UserName(ctx), subscriptionId, ctx.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, MaxioBillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.Cancel(BillingAuth.UserName(ctx), subscriptionId, ctx.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, MaxioBillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.Restart(BillingAuth.UserName(ctx), subscriptionId, ctx.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Switches a subscription to another plan.</summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, PlanHandleRequest request, MaxioBillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.Switch(BillingAuth.UserName(ctx), subscriptionId, request.PlanHandle, ctx.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage on a single day.</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, string? date, MaxioBillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.UsageForDay(BillingAuth.UserName(ctx), subscriptionId, date, ctx.RequestAborted)))
            .Produces<UsageDayDto>().WithTags("BillingEndpoints");
    }
}

using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Shopper-facing subscription billing. The caller is always the JWT's user name; a subscription that is not
/// the caller's is answered as not found.
/// </summary>
public class SubscriptionEndpoints : IEndpoint
{
    private const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    private static string User(HttpContext ctx) =>
        ctx.User.FindFirstValue(ClaimTypes.Name) ?? throw new BillingException(401, "The token carries no user name.");

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Scheme)] async (BillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.ListPlans(ctx.RequestAborted)))
            .Produces<PlanDto[]>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Scheme)] async (SubscribeRequest request, BillingService billing, HttpContext ctx) =>
            {
                var sub = await billing.Subscribe(User(ctx), request.PlanHandle, ctx.RequestAborted);
                return Results.Created($"api/subscriptions/{sub.SubscriptionId}", sub);
            })
            .Produces<SubscriptionDto>(201).WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, BillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.Get(User(ctx), subscriptionId, ctx.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, BillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.Pause(User(ctx), subscriptionId, ctx.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, BillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.Resume(User(ctx), subscriptionId, ctx.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, BillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.Cancel(User(ctx), subscriptionId, ctx.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, BillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.Restart(User(ctx), subscriptionId, ctx.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, SwitchPlanRequest request, BillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.Switch(User(ctx), subscriptionId, request.PlanHandle, ctx.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Scheme)] async (int subscriptionId, string? date, BillingService billing, HttpContext ctx) =>
                Results.Ok(await billing.Usage(User(ctx), subscriptionId, date, ctx.RequestAborted)))
            .Produces<UsageDto>().WithTags("SubscriptionEndpoints");
    }
}

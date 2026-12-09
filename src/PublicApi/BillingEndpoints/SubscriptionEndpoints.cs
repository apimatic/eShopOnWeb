using System;
using System.Globalization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Shopper subscription endpoints. Every one acts on the caller's own subscriptions only.</summary>
public class SubscriptionEndpoints : IEndpoint
{
    private const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = SCHEME)] async (SubscribeRequest request, HttpContext ctx, BillingService billing) =>
                await BillingEndpointBase.Run(ctx, async ct =>
                {
                    var sub = await billing.SubscribeAsync(BillingEndpointBase.UserName(ctx), request.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{sub.Id}", sub);
                }))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, HttpContext ctx, BillingService billing) =>
                await BillingEndpointBase.Run(ctx, async ct =>
                    Results.Ok(await billing.GetAsync(BillingEndpointBase.UserName(ctx), subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, HttpContext ctx, BillingService billing) =>
                await BillingEndpointBase.Run(ctx, async ct =>
                    Results.Ok(await billing.PauseAsync(BillingEndpointBase.UserName(ctx), subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, HttpContext ctx, BillingService billing) =>
                await BillingEndpointBase.Run(ctx, async ct =>
                    Results.Ok(await billing.ResumeAsync(BillingEndpointBase.UserName(ctx), subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, HttpContext ctx, BillingService billing) =>
                await BillingEndpointBase.Run(ctx, async ct =>
                    Results.Ok(await billing.CancelAsync(BillingEndpointBase.UserName(ctx), subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, HttpContext ctx, BillingService billing) =>
                await BillingEndpointBase.Run(ctx, async ct =>
                    Results.Ok(await billing.RestartAsync(BillingEndpointBase.UserName(ctx), subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, SwitchPlanRequest request, HttpContext ctx, BillingService billing) =>
                await BillingEndpointBase.Run(ctx, async ct =>
                    Results.Ok(await billing.SwitchAsync(BillingEndpointBase.UserName(ctx), subscriptionId, request.PlanHandle, ct))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = SCHEME)] async (int subscriptionId, string? date, HttpContext ctx, BillingService billing) =>
                await BillingEndpointBase.Run(ctx, async ct =>
                {
                    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                        throw BillingException.Invalid("Query parameter 'date' is required in the form yyyy-MM-dd.");
                    return Results.Ok(await billing.UsageAsync(BillingEndpointBase.UserName(ctx), subscriptionId, day, ct));
                }))
            .Produces<DayUsageDto>()
            .WithTags("BillingEndpoints");
    }
}

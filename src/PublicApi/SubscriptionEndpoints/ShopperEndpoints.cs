using System;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.MaxioEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Plans and the shopper's own subscriptions. Every route needs a valid JWT.</summary>
public class ShopperEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans", [Authorize(AuthenticationSchemes = Jwt)] (MaxioGateway maxio) =>
            Answer(async () =>
            {
                var (plans, complete) = await maxio.ListPlans();
                return Results.Ok(new { plans, complete });
            })).WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions", [Authorize(AuthenticationSchemes = Jwt)] (SubscribeRequest request, ClaimsPrincipal user, MaxioGateway maxio) =>
            Answer(async () => Caller(user) is { } me
                ? Results.Json(await maxio.Subscribe(me, request.PlanHandle ?? ""), statusCode: 201)
                : Unauthenticated())).WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}", [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, MaxioGateway maxio) =>
            Answer(async () => Caller(user) is { } me ? Results.Ok(await maxio.GetSubscription(me, subscriptionId)) : Unauthenticated()))
            .WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause", [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, MaxioGateway maxio) =>
            Answer(async () => Caller(user) is { } me ? Results.Ok(await maxio.Pause(me, subscriptionId)) : Unauthenticated()))
            .WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume", [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, MaxioGateway maxio) =>
            Answer(async () => Caller(user) is { } me ? Results.Ok(await maxio.Resume(me, subscriptionId)) : Unauthenticated()))
            .WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel", [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, MaxioGateway maxio) =>
            Answer(async () => Caller(user) is { } me ? Results.Ok(await maxio.Cancel(me, subscriptionId)) : Unauthenticated()))
            .WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart", [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, ClaimsPrincipal user, MaxioGateway maxio) =>
            Answer(async () => Caller(user) is { } me ? Results.Ok(await maxio.Restart(me, subscriptionId)) : Unauthenticated()))
            .WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch", [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioGateway maxio) =>
            Answer(async () => Caller(user) is { } me ? Results.Ok(await maxio.Switch(me, subscriptionId, request.PlanHandle ?? "")) : Unauthenticated()))
            .WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage", [Authorize(AuthenticationSchemes = Jwt)] (int subscriptionId, string? date, ClaimsPrincipal user, MaxioGateway maxio) =>
            Answer(async () =>
            {
                if (Caller(user) is not { } me) return Unauthenticated();
                if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    return Results.Json(new { error = "date is required as YYYY-MM-DD." }, statusCode: 400);
                var (d, total, lines) = await maxio.Usage(me, subscriptionId, day);
                return Results.Ok(new { subscriptionId, date = d.ToString("yyyy-MM-dd"), totalQuantity = total, components = lines });
            })).WithTags("SubscriptionEndpoints");
    }
}

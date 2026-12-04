using System;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Subscribes the signed-in shopper to a plan (no card details)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Jwt)] async (JsonElement body, ClaimsPrincipal user, SubscriptionService svc, CancellationToken ct) =>
            {
                var handle = BillingEndpointHelpers.Text(body, "handle", "planHandle")
                    ?? throw BillingException.BadRequest("'handle' (the plan's handle) is required.");
                var dto = await svc.SubscribeAsync(BillingEndpointHelpers.UserName(user), handle, ct);
                return Results.Created($"api/subscriptions/{dto.Id}", dto);
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Shows one of the shopper's subscriptions, including whether it is paid
/// </summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Jwt)] async (string subscriptionId, ClaimsPrincipal user, SubscriptionService svc, CancellationToken ct) =>
                Results.Ok(await svc.GetAsync(BillingEndpointHelpers.UserName(user), SubscriptionId.Parse(subscriptionId), ct)))
            .WithTags("BillingEndpoints");
    }
}

internal static class SubscriptionId
{
    /// <summary>A non-numeric id can never be one of ours: same 404 as an unknown subscription.</summary>
    public static int Parse(string raw) =>
        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id
            : throw BillingException.NotFound("Subscription not found.");
}

/// <summary>
/// Pauses, resumes, cancels or restarts one of the shopper's subscriptions
/// </summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        const string auth = BillingEndpointHelpers.Jwt;

        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = auth)] async (string subscriptionId, ClaimsPrincipal user, SubscriptionService svc, CancellationToken ct) =>
                Results.Ok(await svc.PauseAsync(BillingEndpointHelpers.UserName(user), SubscriptionId.Parse(subscriptionId), ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = auth)] async (string subscriptionId, ClaimsPrincipal user, SubscriptionService svc, CancellationToken ct) =>
                Results.Ok(await svc.ResumeAsync(BillingEndpointHelpers.UserName(user), SubscriptionId.Parse(subscriptionId), ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = auth)] async (string subscriptionId, ClaimsPrincipal user, SubscriptionService svc, CancellationToken ct) =>
                Results.Ok(await svc.CancelAsync(BillingEndpointHelpers.UserName(user), SubscriptionId.Parse(subscriptionId), ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = auth)] async (string subscriptionId, ClaimsPrincipal user, SubscriptionService svc, CancellationToken ct) =>
                Results.Ok(await svc.RestartAsync(BillingEndpointHelpers.UserName(user), SubscriptionId.Parse(subscriptionId), ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Switches one of the shopper's subscriptions (even a canceled one) to another plan
/// </summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Jwt)] async (string subscriptionId, JsonElement body, ClaimsPrincipal user, SubscriptionService svc, CancellationToken ct) =>
            {
                var handle = BillingEndpointHelpers.Text(body, "handle", "planHandle")
                    ?? throw BillingException.BadRequest("'handle' (the new plan's handle) is required.");
                return Results.Ok(await svc.SwitchAsync(BillingEndpointHelpers.UserName(user), SubscriptionId.Parse(subscriptionId), handle, ct));
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// The shopper's metered usage on one day
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = BillingEndpointHelpers.Jwt)] async (string subscriptionId, string? date, ClaimsPrincipal user, SubscriptionService svc, CancellationToken ct) =>
            {
                if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    throw BillingException.BadRequest("'date' is required and must be YYYY-MM-DD.");
                return Results.Ok(await svc.UsageAsync(BillingEndpointHelpers.UserName(user), SubscriptionId.Parse(subscriptionId), day, ct));
            })
            .WithTags("BillingEndpoints");
    }
}

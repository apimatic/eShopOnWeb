using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

internal static class Shopper
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller identity comes from the JWT.</summary>
    public static string Name(ClaimsPrincipal user) => user.Identity?.Name ?? string.Empty;
}

/// <summary>A signed-in shopper subscribes to a plan.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = Shopper.Scheme)]
                (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                    BillingResults.Run(() => billing.SubscribeAsync(Shopper.Name(user), request.PlanHandle, ct),
                        s => Results.Created($"api/subscriptions/{s.Id}", s)))
            .Produces<SubscriptionDto>(201)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>A shopper sees one of their subscriptions.</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
                [Authorize(AuthenticationSchemes = Shopper.Scheme)]
                (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                    BillingResults.Run(() => billing.GetSubscriptionAsync(Shopper.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel and restart a subscription.</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, u, id, ct) => b.PauseAsync(u, id, ct));
        Map(app, "resume", (b, u, id, ct) => b.ResumeAsync(u, id, ct));
        Map(app, "cancel", (b, u, id, ct) => b.CancelAsync(u, id, ct));
        Map(app, "restart", (b, u, id, ct) => b.RestartAsync(u, id, ct));
    }

    private static void Map(IEndpointRouteBuilder app, string action,
        Func<MaxioBillingService, string, int, CancellationToken, Task<SubscriptionDto>> call)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId}}/{action}",
                [Authorize(AuthenticationSchemes = Shopper.Scheme)]
                (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                    BillingResults.Run(() => call(billing, Shopper.Name(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>A shopper switches a subscription to another plan.</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
                [Authorize(AuthenticationSchemes = Shopper.Scheme)]
                (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                    BillingResults.Run(() => billing.SwitchAsync(Shopper.Name(user), subscriptionId, request.PlanHandle, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>A shopper sees their metered usage for one day.</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
                [Authorize(AuthenticationSchemes = Shopper.Scheme)]
                (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                    BillingResults.Run(() => billing.UsageAsync(Shopper.Name(user), subscriptionId, date, ct)))
            .Produces<UsageResult>()
            .WithTags("BillingEndpoints");
    }
}

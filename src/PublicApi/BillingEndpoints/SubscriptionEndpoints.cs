using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class PlanHandleRequest
{
    public string? Handle { get; set; }
    /// <summary>Alias of Handle.</summary>
    public string? PlanHandle { get; set; }

    public string? Resolve(out string? problem)
    {
        problem = null;
        if (!string.IsNullOrWhiteSpace(Handle) && !string.IsNullOrWhiteSpace(PlanHandle) && Handle.Trim() != PlanHandle.Trim())
            problem = "handle and planHandle disagree.";
        var value = string.IsNullOrWhiteSpace(Handle) ? PlanHandle : Handle;
        if (string.IsNullOrWhiteSpace(value)) problem ??= "The plan's handle is required.";
        return value?.Trim();
    }
}

internal static class SubscriptionRoutes
{
    public static bool TryId(string raw, out int id) => int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out id);

    public static IResult NotFound() => BillingEndpointSupport.Refuse(404, "Subscription not found.");
}

/// <summary>
/// A signed-in shopper subscribes to a plan (no card details)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingEndpointSupport.SCHEME)]
            (PlanHandleRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var handle = request.Resolve(out var problem);
                if (problem != null) return Task.FromResult(BillingEndpointSupport.Refuse(400, problem));
                return BillingEndpointSupport.RunAsync(token => billing.SubscribeAsync(BillingEndpointSupport.Username(user), handle!, token), ct, 201);
            })
            .Produces<SubscriptionDto>(201)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// A shopper sees one of their subscriptions
/// </summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = BillingEndpointSupport.SCHEME)]
            (string subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                !SubscriptionRoutes.TryId(subscriptionId, out var id)
                    ? Task.FromResult(SubscriptionRoutes.NotFound())
                    : BillingEndpointSupport.RunAsync(token => billing.GetAsync(BillingEndpointSupport.Username(user), id, token), ct))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// Pause, resume, cancel and restart a shopper's own subscription
/// </summary>
public class SubscriptionStatusEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, u, id, ct) => b.PauseAsync(u, id, ct));
        Map(app, "resume", (b, u, id, ct) => b.ResumeAsync(u, id, ct));
        Map(app, "cancel", (b, u, id, ct) => b.CancelAsync(u, id, ct));
        Map(app, "restart", (b, u, id, ct) => b.RestartAsync(u, id, ct));
    }

    private static void Map(IEndpointRouteBuilder app, string action,
        Func<BillingService, string, int, CancellationToken, Task<SubscriptionDto>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId}}/{action}",
            [Authorize(AuthenticationSchemes = BillingEndpointSupport.SCHEME)]
            (string subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                !SubscriptionRoutes.TryId(subscriptionId, out var id)
                    ? Task.FromResult(SubscriptionRoutes.NotFound())
                    : BillingEndpointSupport.RunAsync(token => run(billing, BillingEndpointSupport.Username(user), id, token), ct))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// A shopper switches a subscription to another plan
/// </summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = BillingEndpointSupport.SCHEME)]
            (string subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                if (!SubscriptionRoutes.TryId(subscriptionId, out var id)) return Task.FromResult(SubscriptionRoutes.NotFound());
                var handle = request.Resolve(out var problem);
                if (problem != null) return Task.FromResult(BillingEndpointSupport.Refuse(400, problem));
                return BillingEndpointSupport.RunAsync(token => billing.SwitchAsync(BillingEndpointSupport.Username(user), id, handle!, token), ct);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>
/// A shopper sees their metered usage on one day
/// </summary>
public class UsageForDayEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = BillingEndpointSupport.SCHEME)]
            (string subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                if (!SubscriptionRoutes.TryId(subscriptionId, out var id)) return Task.FromResult(SubscriptionRoutes.NotFound());
                if (date == null || date.Trim().Length != 10 || !BillingDates.TryParse(date, out var day))
                    return Task.FromResult(BillingEndpointSupport.Refuse(400, "date must be YYYY-MM-DD."));
                return BillingEndpointSupport.RunAsync(token => billing.UsageForDayAsync(BillingEndpointSupport.Username(user), id, day, token), ct);
            })
            .Produces<UsageForDayResponse>()
            .WithTags("BillingEndpoints");
    }
}

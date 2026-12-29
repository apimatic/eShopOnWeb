using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record ListPlansResponse(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

public record ListSubscriptionsResponse(IReadOnlyList<SubscriptionInfo> Subscriptions);

/// <summary>Caller identity always comes from the JWT, never from a body or route value.</summary>
internal static class Subscriber
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    public static async Task<SubscriberIdentity?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name)) return null;
        var user = await users.FindByNameAsync(name);
        return new SubscriberIdentity(name, user?.Email);
    }
}

/// <summary>Lists the plans of the configured product family</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
                [Authorize(AuthenticationSchemes = Subscriber.Scheme)] async (ISubscriptionService service, CancellationToken ct) =>
                {
                    var listing = await service.ListPlansAsync(ct);
                    return Results.Ok(new ListPlansResponse(listing.Plans, listing.IsComplete));
                })
            .Produces<ListPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Subscribes the caller to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = Subscriber.Scheme)] async (SubscribeRequest request, ClaimsPrincipal principal,
                    UserManager<ApplicationUser> users, ISubscriptionService service, CancellationToken ct) =>
                {
                    var who = await Subscriber.ResolveAsync(principal, users);
                    if (who is null) return Results.Unauthorized();
                    return Results.Ok(await service.SubscribeAsync(who, request.PlanHandle ?? "", ct));
                })
            .Produces<SubscriptionInfo>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Lists the caller's subscriptions</summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
                [Authorize(AuthenticationSchemes = Subscriber.Scheme)] async (ClaimsPrincipal principal,
                    UserManager<ApplicationUser> users, ISubscriptionService service, CancellationToken ct) =>
                {
                    var who = await Subscriber.ResolveAsync(principal, users);
                    if (who is null) return Results.Unauthorized();
                    return Results.Ok(new ListSubscriptionsResponse(await service.ListSubscriptionsAsync(who, ct)));
                })
            .Produces<ListSubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Moves one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
                [Authorize(AuthenticationSchemes = Subscriber.Scheme)] async (int subscriptionId, SwitchPlanRequest request,
                    ClaimsPrincipal principal, UserManager<ApplicationUser> users, ISubscriptionService service,
                    CancellationToken ct) =>
                {
                    var who = await Subscriber.ResolveAsync(principal, users);
                    if (who is null) return Results.Unauthorized();
                    return Results.Ok(await service.SwitchPlanAsync(who, subscriptionId, request.PlanHandle ?? "", ct));
                })
            .Produces<SubscriptionInfo>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Cancels one of the caller's subscriptions</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
                [Authorize(AuthenticationSchemes = Subscriber.Scheme)] async (int subscriptionId, ClaimsPrincipal principal,
                    UserManager<ApplicationUser> users, ISubscriptionService service, CancellationToken ct) =>
                {
                    var who = await Subscriber.ResolveAsync(principal, users);
                    if (who is null) return Results.Unauthorized();
                    return Results.Ok(await service.CancelAsync(who, subscriptionId, ct));
                })
            .Produces<SubscriptionInfo>()
            .WithTags("SubscriptionEndpoints");
    }
}

using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionAuth
{
    public const string Tag = "SubscriptionEndpoints";

    /// <summary>The caller's identity always comes from the JWT, never from the body or route.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } n ? n : null;
}

/// <summary>Lists the plans the shop offers (the configured Maxio product family).</summary>
public class SubscriptionPlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionBillingService billing, CancellationToken ct) =>
            {
                var result = await billing.ListPlansAsync(ct);
                return Results.Ok(new SubscriptionPlanListResponse(Guid.NewGuid())
                {
                    Plans = result.Plans,
                    Truncated = result.Truncated,
                });
            })
            .Produces<SubscriptionPlanListResponse>()
            .WithTags(SubscriptionAuth.Tag);
    }
}

/// <summary>Subscribes the caller to a plan (idempotent per user + plan).</summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleRequest body, ClaimsPrincipal principal, UserManager<ApplicationUser> users,
                ISubscriptionBillingService billing, CancellationToken ct) =>
            {
                var name = SubscriptionAuth.UserName(principal);
                if (name is null) return Results.Unauthorized();
                var plan = body?.Resolve();
                if (plan is null) return Results.BadRequest(new { message = "planHandle is required." });

                var appUser = await users.FindByNameAsync(name);
                var email = string.IsNullOrWhiteSpace(appUser?.Email) ? name : appUser!.Email!;
                var subscription = await billing.SubscribeAsync(new BillingUser(name, email), plan, ct);
                return Results.Ok(new SubscriptionResponse(Guid.NewGuid()) { Subscription = subscription });
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionAuth.Tag);
    }
}

/// <summary>Lists the caller's own subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal principal, ISubscriptionBillingService billing, CancellationToken ct) =>
            {
                var name = SubscriptionAuth.UserName(principal);
                if (name is null) return Results.Unauthorized();
                var subs = await billing.ListSubscriptionsAsync(name, ct);
                return Results.Ok(new SubscriptionListResponse(Guid.NewGuid()) { Subscriptions = subs });
            })
            .Produces<SubscriptionListResponse>()
            .WithTags(SubscriptionAuth.Tag);
    }
}

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanHandleRequest body, ClaimsPrincipal principal,
                ISubscriptionBillingService billing, CancellationToken ct) =>
            {
                var name = SubscriptionAuth.UserName(principal);
                if (name is null) return Results.Unauthorized();
                var plan = body?.Resolve();
                if (plan is null) return Results.BadRequest(new { message = "planHandle is required." });

                var subscription = await billing.SwitchPlanAsync(name, subscriptionId, plan, ct);
                return Results.Ok(new SubscriptionResponse(Guid.NewGuid()) { Subscription = subscription });
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionAuth.Tag);
    }
}

/// <summary>Cancels one of the caller's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal principal, ISubscriptionBillingService billing, CancellationToken ct) =>
            {
                var name = SubscriptionAuth.UserName(principal);
                if (name is null) return Results.Unauthorized();
                var subscription = await billing.CancelAsync(name, subscriptionId, ct);
                return Results.Ok(new SubscriptionResponse(Guid.NewGuid()) { Subscription = subscription });
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionAuth.Tag);
    }
}

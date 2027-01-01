using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    public const string Tag = "SubscriptionEndpoints";
    public const string IdempotencyHeader = "Idempotency-Key";

    public static string? KeyOf(HttpRequest request)
    {
        var key = request.Headers[IdempotencyHeader].FirstOrDefault();
        return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    }
}

/// <summary>Lists the plans offered in the configured Maxio product family.</summary>
public class SubscriptionPlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscriptionService service, CancellationToken ct) =>
            {
                var (plans, complete) = await service.ListPlansAsync(ct);
                return Results.Ok(new ListSubscriptionPlansResponse { Plans = plans, IsComplete = complete });
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }
}

/// <summary>Subscribes the caller to a plan.</summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleRequest? request, HttpContext http, SubscriptionService service) =>
            {
                var plan = request?.Resolved ?? service.DefaultPlanHandle
                    ?? throw new SubscriptionException(400, "planHandle is required.");
                var user = await service.ResolveUserAsync(http.User);
                var sub = await service.SubscribeAsync(user, plan, SubscriptionEndpointSupport.KeyOf(http.Request));
                return Results.Ok(new SubscriptionResponse { Subscription = sub });
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }
}

/// <summary>Lists the caller's own subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, SubscriptionService service, CancellationToken ct) =>
            {
                var user = await service.ResolveUserAsync(http.User);
                var (subs, complete) = await service.ListMineAsync(user, ct);
                return Results.Ok(new ListMySubscriptionsResponse { Subscriptions = subs, IsComplete = complete });
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }
}

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanHandleRequest? request, HttpContext http, SubscriptionService service) =>
            {
                var plan = request?.Resolved ?? throw new SubscriptionException(400, "planHandle is required.");
                var user = await service.ResolveUserAsync(http.User);
                var sub = await service.SwitchAsync(user, subscriptionId, plan);
                return Results.Ok(new SubscriptionResponse { Subscription = sub });
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }
}

/// <summary>Cancels one of the caller's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, HttpContext http, SubscriptionService service) =>
            {
                var user = await service.ResolveUserAsync(http.User);
                var sub = await service.CancelAsync(user, subscriptionId);
                return Results.Ok(new SubscriptionResponse { Subscription = sub });
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }
}

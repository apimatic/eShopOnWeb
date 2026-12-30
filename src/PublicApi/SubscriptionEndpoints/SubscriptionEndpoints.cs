using System.Collections.Generic;
using System.Linq;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Tag = "SubscriptionEndpoints";

    public static async Task<(SubscriberIdentity? User, IResult? Failure)> Caller(ISubscriberResolver resolver, ClaimsPrincipal principal)
    {
        var user = await resolver.ResolveAsync(principal);
        return user is null ? (null, Results.Unauthorized()) : (user, null);
    }
}

/// <summary>Lists the plans the configured product family offers.</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = SubscriptionEndpointSupport.Scheme)] async
            (IMaxioBillingService billing, CancellationToken ct) =>
            {
                var request = new ListSubscriptionPlansRequest();
                var catalog = await billing.ListPlansAsync(ct);
                return Results.Ok(new ListSubscriptionPlansResponse(request.CorrelationId())
                {
                    Plans = catalog.Plans.ToList(),
                    Truncated = catalog.Truncated,
                });
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }
}

/// <summary>Subscribes the caller to a plan.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = SubscriptionEndpointSupport.Scheme)] async
            (SubscribeBody? body, ClaimsPrincipal principal, ISubscriberResolver resolver, IMaxioBillingService billing) =>
            {
                var (user, failure) = await SubscriptionEndpointSupport.Caller(resolver, principal);
                if (failure is not null) return failure;
                return await Handle(new SubscribeRequest { PlanHandle = body?.PlanHandle }, user!, billing);
            })
            .Produces<SubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    private static async Task<IResult> Handle(SubscribeRequest request, SubscriberIdentity user, IMaxioBillingService billing)
    {
        var result = await billing.SubscribeAsync(user, request.PlanHandle, default);
        var body = new SubscriptionResponse(request.CorrelationId()) { Subscription = result.Subscription };
        return result.Created
            ? Results.Created($"api/my-subscriptions", body)
            : Results.Ok(body);
    }
}

/// <summary>The caller's own subscriptions.</summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = SubscriptionEndpointSupport.Scheme)] async
            (ClaimsPrincipal principal, ISubscriberResolver resolver, IMaxioBillingService billing, CancellationToken ct) =>
            {
                var (user, failure) = await SubscriptionEndpointSupport.Caller(resolver, principal);
                if (failure is not null) return failure;
                var request = new ListMySubscriptionsRequest();
                var subs = await billing.ListSubscriptionsAsync(user!, ct);
                return Results.Ok(new ListMySubscriptionsResponse(request.CorrelationId()) { Subscriptions = subs.ToList() });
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
            [Authorize(AuthenticationSchemes = SubscriptionEndpointSupport.Scheme)] async
            (int subscriptionId, SwitchPlanBody? body, ClaimsPrincipal principal, ISubscriberResolver resolver, IMaxioBillingService billing) =>
            {
                var (user, failure) = await SubscriptionEndpointSupport.Caller(resolver, principal);
                if (failure is not null) return failure;
                var request = new SwitchSubscriptionRequest { SubscriptionId = subscriptionId, PlanHandle = body?.PlanHandle };
                var sub = await billing.SwitchAsync(user!, subscriptionId, request.PlanHandle ?? "", default);
                return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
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
            [Authorize(AuthenticationSchemes = SubscriptionEndpointSupport.Scheme)] async
            (int subscriptionId, ClaimsPrincipal principal, ISubscriberResolver resolver, IMaxioBillingService billing) =>
            {
                var (user, failure) = await SubscriptionEndpointSupport.Caller(resolver, principal);
                if (failure is not null) return failure;
                var request = new CancelSubscriptionRequest { SubscriptionId = subscriptionId };
                var sub = await billing.CancelAsync(user!, subscriptionId, default);
                return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }
}

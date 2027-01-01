using System.Linq;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the subscription plans this shop offers.</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, UserManager<ApplicationUser> userManager, ISubscriptionBillingService billing,
                ILogger<ListSubscriptionPlansEndpoint> logger, CancellationToken ct) =>
            {
                return await SubscriptionEndpointSupport.RunAsync(user, userManager, logger, "subscription-plans", async _ =>
                {
                    var catalog = await billing.ListPlansAsync(ct);
                    return Results.Ok(new ListSubscriptionPlansResponse
                    {
                        Truncated = catalog.Truncated,
                        Plans = catalog.Plans.Select(p => new SubscriptionPlanDto
                        {
                            Handle = p.Handle, Name = p.Name, Description = p.Description,
                            PriceInCents = p.PriceInCents, Interval = p.Interval, IntervalUnit = p.IntervalUnit
                        }).ToList()
                    });
                });
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Subscribes the caller to a plan (idempotent per plan while it is held).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager,
                ISubscriptionBillingService billing, ILogger<SubscribeEndpoint> logger, CancellationToken ct) =>
            {
                return await SubscriptionEndpointSupport.RunAsync(user, userManager, logger, "subscribe", async subscriber =>
                {
                    var result = await billing.SubscribeAsync(subscriber, request.PlanHandle ?? "", ct);
                    var body = new SubscriptionResponse(request.CorrelationId()) { Subscription = SubscriptionDto.From(result.Subscription) };
                    return result.Created
                        ? Results.Created($"api/my-subscriptions", body)
                        : Results.Ok(body);
                });
            })
            .Produces<SubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Lists the caller's subscriptions, history included.</summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, UserManager<ApplicationUser> userManager, ISubscriptionBillingService billing,
                ILogger<ListMySubscriptionsEndpoint> logger, CancellationToken ct) =>
            {
                return await SubscriptionEndpointSupport.RunAsync(user, userManager, logger, "my-subscriptions", async subscriber =>
                {
                    var subs = await billing.ListSubscriptionsAsync(subscriber, ct);
                    return Results.Ok(new ListMySubscriptionsResponse
                    {
                        Subscriptions = subs.Select(SubscriptionDto.From).ToList()
                    });
                });
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager,
                ISubscriptionBillingService billing, ILogger<SwitchSubscriptionPlanEndpoint> logger, CancellationToken ct) =>
            {
                return await SubscriptionEndpointSupport.RunAsync(user, userManager, logger, "switch", async subscriber =>
                {
                    var sub = await billing.SwitchPlanAsync(subscriber, SubscriptionEndpointSupport.ParseId(subscriptionId), request.PlanHandle ?? "", ct);
                    return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = SubscriptionDto.From(sub) });
                });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Cancels one of the caller's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string subscriptionId, ClaimsPrincipal user, UserManager<ApplicationUser> userManager,
                ISubscriptionBillingService billing, ILogger<CancelSubscriptionEndpoint> logger, CancellationToken ct) =>
            {
                return await SubscriptionEndpointSupport.RunAsync(user, userManager, logger, "cancel", async subscriber =>
                {
                    var sub = await billing.CancelAsync(subscriber, SubscriptionEndpointSupport.ParseId(subscriptionId), ct);
                    return Results.Ok(new SubscriptionResponse { Subscription = SubscriptionDto.From(sub) });
                });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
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

/// <summary>Lists the subscription plans the shop offers</summary>
public class SubscriptionPlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService subscriptions, CancellationToken ct) =>
                await SubscriptionEndpointSupport.Run(async () =>
                {
                    var result = await subscriptions.GetPlansAsync(ct);
                    return Results.Ok(new ListSubscriptionPlansResponse(Guid.NewGuid())
                    {
                        Plans = result.Plans.ToList(),
                        IsComplete = result.IsComplete,
                    });
                }))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Subscribes the caller to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest? request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager,
                ISubscriptionService subscriptions, CancellationToken ct) =>
            {
                var userName = SubscriptionEndpointSupport.UserName(user);
                if (string.IsNullOrWhiteSpace(userName)) return Results.Unauthorized();
                var identityUser = await userManager.FindByNameAsync(userName);
                var email = identityUser?.Email ?? userName;

                return await SubscriptionEndpointSupport.Run(async () =>
                {
                    var result = await subscriptions.SubscribeAsync(userName, email, request?.PlanHandle, ct);
                    var body = new SubscriptionResponse(Guid.NewGuid()) { Subscription = result.Subscription };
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

/// <summary>Lists the caller's subscriptions</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService subscriptions, CancellationToken ct) =>
            {
                var userName = SubscriptionEndpointSupport.UserName(user);
                if (string.IsNullOrWhiteSpace(userName)) return Results.Unauthorized();
                return await SubscriptionEndpointSupport.Run(async () =>
                {
                    var result = await subscriptions.ListAsync(userName, ct);
                    return Results.Ok(new ListSubscriptionsResponse(Guid.NewGuid())
                    {
                        Subscriptions = result.Subscriptions.ToList(),
                        IsComplete = result.IsComplete,
                    });
                });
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
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest? request, ClaimsPrincipal user,
                ISubscriptionService subscriptions, CancellationToken ct) =>
            {
                var userName = SubscriptionEndpointSupport.UserName(user);
                if (string.IsNullOrWhiteSpace(userName)) return Results.Unauthorized();
                return await SubscriptionEndpointSupport.Run(async () =>
                {
                    var result = await subscriptions.SwitchAsync(userName, subscriptionId, request?.PlanHandle ?? "", ct);
                    return Results.Ok(new SubscriptionResponse(Guid.NewGuid()) { Subscription = result });
                });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Cancels one of the caller's subscriptions</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService subscriptions, CancellationToken ct) =>
            {
                var userName = SubscriptionEndpointSupport.UserName(user);
                if (string.IsNullOrWhiteSpace(userName)) return Results.Unauthorized();
                return await SubscriptionEndpointSupport.Run(async () =>
                {
                    var result = await subscriptions.CancelAsync(userName, subscriptionId, ct);
                    return Results.Ok(new SubscriptionResponse(Guid.NewGuid()) { Subscription = result });
                });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

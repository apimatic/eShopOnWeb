using System;
using System.Linq;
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
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Shared by the subscription endpoints: the caller is always the JWT's identity, never a body/query value.</summary>
internal static class SubscriptionCaller
{
    public static async Task<ApplicationUser?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var name = principal.Identity?.Name;
        return string.IsNullOrWhiteSpace(name) ? null : await users.FindByNameAsync(name);
    }

    public static SubscriptionDto ToDto(SubscriptionView v) => new()
    {
        PlanHandle = v.PlanHandle,
        PlanName = v.PlanName,
        PriceInCents = v.PriceInCents,
        State = v.State,
        NextBillingDate = v.NextBillingDate,
        SubscriptionId = v.MaxioSubscriptionId,
        Available = v.Available,
    };
}

/// <summary>Lists the plans of the configured Maxio product family</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService subscriptions, CancellationToken ct) =>
            {
                var response = new ListSubscriptionPlansResponse(Guid.NewGuid());
                var list = await subscriptions.ListPlansAsync(ct);
                response.Plans = list.Plans.Select(p => new SubscriptionPlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name,
                    PriceInCents = p.PriceInCents,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit,
                    Subscribable = p.Subscribable,
                }).ToList();
                response.IsComplete = list.IsComplete;
                return Results.Ok(response);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Subscribes the authenticated user to a plan (idempotent per user and plan)</summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> users,
             ISubscriptionService subscriptions, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.PlanHandle))
                    return Results.BadRequest(new { message = "planHandle is required." });

                var user = await SubscriptionCaller.ResolveAsync(principal, users);
                if (user is null) return Results.Unauthorized();

                var result = await subscriptions.SubscribeAsync(
                    user.Id, user.Email ?? user.UserName ?? string.Empty, user.UserName ?? string.Empty,
                    request.PlanHandle.Trim(), ct);

                var response = new CreateSubscriptionResponse(request.CorrelationId())
                {
                    Status = result.Outcome.ToString().ToLowerInvariant(),
                    Message = result.Message,
                    Subscription = result.Subscription is null ? null : SubscriptionCaller.ToDto(result.Subscription),
                };

                return result.Outcome switch
                {
                    SubscribeOutcome.Created => Results.Created("api/my-subscriptions", response),
                    SubscribeOutcome.Existing => Results.Ok(response),
                    _ => Results.Accepted("api/my-subscriptions", response),
                };
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status202Accepted)
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Lists the authenticated user's subscriptions</summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal principal, UserManager<ApplicationUser> users, ISubscriptionService subscriptions, CancellationToken ct) =>
            {
                var user = await SubscriptionCaller.ResolveAsync(principal, users);
                if (user is null) return Results.Unauthorized();

                var views = await subscriptions.ListMySubscriptionsAsync(user.Id, ct);
                var response = new ListMySubscriptionsResponse(Guid.NewGuid())
                {
                    Subscriptions = views.Select(SubscriptionCaller.ToDto).ToList(),
                };
                return Results.Ok(response);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

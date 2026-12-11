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
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans on offer
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) =>
            {
                return await HandleAsync(service, ct);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService service, CancellationToken ct)
    {
        var response = new ListSubscriptionPlansResponse();
        try
        {
            var plans = await service.ListPlansAsync(ct);
            response.Plans.AddRange(plans.Select(SubscriptionPlanDto.From));
            return Results.Ok(response);
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointSupport.ToResult(ex);
        }
    }
}

/// <summary>
/// Subscribes the signed-in user to a plan (idempotent)
/// </summary>
public class CreateSubscriptionEndpoint
    : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager,
                ISubscriptionService service, CancellationToken ct) =>
            {
                return await HandleAsync(request, user, userManager, service, ct);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ClaimsPrincipal user,
        UserManager<ApplicationUser> userManager, ISubscriptionService service, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            return Results.Problem("planHandle is required.", statusCode: StatusCodes.Status400BadRequest);

        var subscriber = await SubscriptionEndpointSupport.ResolveSubscriberAsync(user, userManager);
        if (subscriber is null) return Results.Unauthorized();

        try
        {
            // The write is not tied to the caller's abort token: the service runs it on its own budget.
            var subscription = await service.SubscribeAsync(subscriber, request.PlanHandle.Trim(), ct);
            return Results.Ok(new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = SubscriptionDto.From(subscription)
            });
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointSupport.ToResult(ex);
        }
    }
}

/// <summary>
/// Lists the signed-in user's subscriptions
/// </summary>
public class MySubscriptionsEndpoint
    : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, UserManager<ApplicationUser> userManager, ISubscriptionService service,
                CancellationToken ct) =>
            {
                return await HandleAsync(user, userManager, service, ct);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, UserManager<ApplicationUser> userManager,
        ISubscriptionService service, CancellationToken ct)
    {
        var subscriber = await SubscriptionEndpointSupport.ResolveSubscriberAsync(user, userManager);
        if (subscriber is null) return Results.Unauthorized();

        try
        {
            var subscriptions = await service.ListSubscriptionsAsync(subscriber, ct);
            var response = new ListMySubscriptionsResponse();
            response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.From));
            return Results.Ok(response);
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointSupport.ToResult(ex);
        }
    }
}

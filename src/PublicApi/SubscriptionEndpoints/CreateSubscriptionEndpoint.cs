using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the signed-in shopper to a plan. Safe to repeat.
/// </summary>
public class CreateSubscriptionEndpoint
    : IEndpoint<IResult, CreateSubscriptionRequest, SubscriptionCaller, ISubscriptionService>
{
    private const int MaxPlanHandleLength = 256;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager,
                ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                var caller = await SubscriptionCaller.FromAsync(user, userManager, cancellationToken);
                return caller is null
                    ? Results.Unauthorized()
                    : await HandleAsync(request, caller, subscriptionService);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status202Accepted)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, SubscriptionCaller caller,
        ISubscriptionService subscriptionService)
    {
        var planHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(planHandle) || planHandle.Length > MaxPlanHandleLength)
        {
            throw new BillingException(BillingFailure.InvalidPlan,
                "planHandle is required. GET /api/subscription-plans lists the available plans.");
        }

        var result = await subscriptionService.SubscribeAsync(caller.Subscriber, planHandle, caller.RequestAborted);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = result.Subscription is null ? null : SubscriptionDto.From(result.Subscription)
        };

        switch (result.Outcome)
        {
            case SubscribeOutcome.Created:
                response.Result = "created";
                response.Message = "You are subscribed.";
                return Results.Created("api/my-subscriptions", response);

            case SubscribeOutcome.AlreadySubscribed:
                response.Result = "already_subscribed";
                response.Message = "You already have a subscription to this plan.";
                return Results.Ok(response);

            default:
                response.Result = "pending";
                response.Message = "The billing system has not confirmed your subscription yet. " +
                                   "Check GET /api/my-subscriptions before trying again.";
                return Results.Accepted("api/my-subscriptions", response);
        }
    }
}

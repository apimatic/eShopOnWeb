using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public const int MaxPlanHandleLength = 255;
    private const string MySubscriptionsRoute = "api/my-subscriptions";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest? request, ClaimsPrincipal user, HttpResponse httpResponse,
                ISubscriberResolver subscriberResolver, ISubscriptionService subscriptionService,
                CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, user, httpResponse, subscriberResolver, subscriptionService, cancellationToken);
            })
            .Accepts<CreateSubscriptionRequest>("application/json")
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status422UnprocessableEntity)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest? request, ClaimsPrincipal user, HttpResponse httpResponse,
        ISubscriberResolver subscriberResolver, ISubscriptionService subscriptionService, CancellationToken cancellationToken)
    {
        var planHandle = request?.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(planHandle))
        {
            return ApiErrors.Result(StatusCodes.Status400BadRequest, ApiErrors.InvalidRequest,
                "planHandle is required: send the handle of a plan returned by GET api/subscription-plans.");
        }

        if (planHandle.Length > MaxPlanHandleLength)
        {
            return ApiErrors.Result(StatusCodes.Status400BadRequest, ApiErrors.InvalidRequest,
                $"planHandle must be at most {MaxPlanHandleLength} characters.");
        }

        // Who subscribes always comes from the token — the request cannot name another shopper.
        var subscriber = await subscriberResolver.ResolveAsync(user);
        if (subscriber is null)
        {
            return Results.Unauthorized();
        }

        var result = await subscriptionService.SubscribeAsync(subscriber, planHandle, cancellationToken);

        var response = new CreateSubscriptionResponse(request!.CorrelationId())
        {
            PlanHandle = result.PlanHandle,
            Subscription = result.Subscription?.ToDto(),
        };

        switch (result.Outcome)
        {
            case SubscribeOutcome.Created:
                response.Status = CreateSubscriptionResponse.StatusCreated;
                return Results.Created(MySubscriptionsRoute, response);

            case SubscribeOutcome.AlreadySubscribed:
                response.Status = CreateSubscriptionResponse.StatusAlreadySubscribed;
                response.Message = "You are already subscribed to this plan; no new subscription was created.";
                return Results.Ok(response);

            default:
                response.Status = CreateSubscriptionResponse.StatusPending;
                response.Message = "Your subscription request was received and is being confirmed with the billing provider. " +
                                   "Repeat this request or check api/my-subscriptions in a few seconds; you will not be subscribed twice.";
                httpResponse.Headers.RetryAfter = "5";
                return Results.Accepted(MySubscriptionsRoute, response);
        }
    }
}

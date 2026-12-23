using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a subscription plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ICurrentSubscriberProvider, ISubscriptionService>
{
    private const int MaxPlanHandleLength = 200;
    private const int MaxNameLength = 100;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ICurrentSubscriberProvider subscriberProvider, ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, subscriberProvider, subscriptionService, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status422UnprocessableEntity)
            .Produces(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, ICurrentSubscriberProvider subscriberProvider, ISubscriptionService subscriptionService)
    {
        return HandleAsync(request, subscriberProvider, subscriptionService, CancellationToken.None);
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ICurrentSubscriberProvider subscriberProvider,
        ISubscriptionService subscriptionService, CancellationToken cancellationToken)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        var planHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(planHandle))
        {
            return ApiError.Result(StatusCodes.Status400BadRequest,
                "planHandle is required. Use a handle returned by GET api/subscription-plans.");
        }

        if (planHandle.Length > MaxPlanHandleLength ||
            request.FirstName?.Length > MaxNameLength ||
            request.LastName?.Length > MaxNameLength)
        {
            return ApiError.Result(StatusCodes.Status400BadRequest, "planHandle, firstName or lastName is too long.");
        }

        // The caller's identity comes from the bearer token only - never from the request body.
        var subscriber = await subscriberProvider.GetAsync(request.FirstName, request.LastName);
        if (subscriber is null)
        {
            return Results.Unauthorized();
        }

        var result = await subscriptionService.SubscribeAsync(subscriber, planHandle, cancellationToken);

        response.Subscription = SubscriptionDto.From(result.Subscription);
        response.Created = result.Created;

        return result.Created
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }
}

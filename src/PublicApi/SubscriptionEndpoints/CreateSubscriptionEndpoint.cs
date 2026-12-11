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

/// <summary>
/// Subscribes the authenticated user to a plan. Idempotent per (user, plan): a repeated or concurrent
/// request never creates a second Maxio customer or subscription.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal caller, ISubscriptionService subscriptionService, CancellationToken requestAborted) =>
            {
                request.Caller = caller;
                request.RequestAborted = requestAborted;
                return await HandleAsync(request, subscriptionService);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status202Accepted)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService subscriptionService)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        var user = await subscriptionService.ResolveUserAsync(request.Caller);
        var result = await subscriptionService.SubscribeAsync(user,
            new SubscribeCommand(request.PlanHandle, request.FirstName, request.LastName),
            request.RequestAborted);

        response.Subscription = SubscriptionDto.From(result.Subscription);
        switch (result.Outcome)
        {
            case SubscribeOutcome.Created:
                response.Status = CreateSubscriptionResponse.StatusCreated;
                return Results.Created("api/my-subscriptions", response);
            case SubscribeOutcome.AlreadySubscribed:
                response.Status = CreateSubscriptionResponse.StatusAlreadySubscribed;
                return Results.Ok(response);
            default:
                response.Status = CreateSubscriptionResponse.StatusPendingConfirmation;
                return Results.Accepted("api/my-subscriptions", response);
        }
    }
}

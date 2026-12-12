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
/// Subscribes the calling shopper to a plan. Idempotent per shopper: repeating the request (a double-click, a client
/// retry) never creates a second billing customer or subscription.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                // Identity comes from the token only.
                request.UserName = user.FindFirstValue(ClaimTypes.Name) ?? string.Empty;
                return await HandleAsync(request, billing, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status202Accepted)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionBillingService billing) =>
        HandleAsync(request, billing, CancellationToken.None);

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionBillingService billing, CancellationToken cancellationToken)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());
        var outcome = await billing.SubscribeAsync(request.UserName, request.PlanHandle, cancellationToken);

        response.PlanHandle = outcome.PlanHandle;
        response.Subscription = outcome.Subscription is null ? null : SubscriptionDto.From(outcome.Subscription);
        switch (outcome.Kind)
        {
            case SubscribeOutcomeKind.Created:
                response.Status = "created";
                return Results.Created("api/my-subscriptions", response);
            case SubscribeOutcomeKind.AlreadySubscribed:
                response.Status = "already_subscribed";
                response.Message = "You are already subscribed to this plan.";
                return Results.Ok(response);
            default:
                response.Status = "pending_confirmation";
                response.Message = "Your subscription request was sent but could not be confirmed yet. Check GET /api/my-subscriptions shortly.";
                return Results.Accepted("api/my-subscriptions", response);
        }
    }
}

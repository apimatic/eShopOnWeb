using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Repeated calls are safe: Maxio
/// is checked for an existing customer and subscription before anything is created.
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ISubscriptionService subscriptionService, ClaimsPrincipal user, CancellationToken cancellationToken) =>
            {
                var email = SubscriptionIdentity.GetEmail(user);
                if (email is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(request, email, subscriptionService, cancellationToken);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Subscribe the authenticated user to a plan",
                Description = "Creates or returns an idempotent Maxio subscription for the JWT-authenticated user.",
                OperationId = "subscriptions.create",
                Tags = new[] { "SubscriptionEndpoints" }
            })
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, string userEmail,
        ISubscriptionService subscriptionService, CancellationToken cancellationToken = default)
    {
        var response = new SubscribeResponse(request.CorrelationId());

        var subscription = await subscriptionService.SubscribeAsync(userEmail, request.PlanHandle, cancellationToken);
        response.Subscription = Map(subscription);

        return subscription.AlreadyExisting
            ? Results.Ok(response)
            : Results.Created("/api/my-subscriptions", response);
    }

    internal static SubscriptionDto Map(ApplicationCore.Subscriptions.SubscriptionDetails subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        Price = subscription.Price,
        NextBillingDate = subscription.NextBillingDate,
        ActivatedAt = subscription.ActivatedAt,
        CreatedAt = subscription.CreatedAt,
        CustomerId = subscription.CustomerId,
        AlreadyExisting = subscription.AlreadyExisting
    };
}

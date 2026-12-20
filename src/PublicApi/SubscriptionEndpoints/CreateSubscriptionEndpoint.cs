using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Safe to retry: an existing
/// active subscription for the same shopper is returned instead of a duplicate.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, ClaimsPrincipal, CreateSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, CreateSubscriptionRequest request, ISubscriptionService subscriptionService) =>
                await HandleAsync(user, request, subscriptionService))
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status502BadGateway)
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Subscribes the current shopper to a plan",
                Description = "Ensures a Maxio customer exists for the JWT identity, then creates (or returns the existing) subscription.",
                OperationId = "subscriptions.create",
                Tags = new[] { "SubscriptionEndpoints" }
            })
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        ClaimsPrincipal user,
        CreateSubscriptionRequest request,
        ISubscriptionService subscriptionService)
    {
        var customerReference = SubscriptionIdentity.CustomerReferenceFrom(user);
        if (customerReference is null)
        {
            return Results.Unauthorized();
        }

        var result = await subscriptionService.SubscribeAsync(customerReference, request.PlanHandle, CancellationToken.None);

        var response = new CreateSubscriptionResponse
        {
            Subscription = result.Subscription,
            Created = result.Created,
            CustomerReference = customerReference
        };

        return result.Created
            ? Results.Created("/api/my-subscriptions", response)
            : Results.Ok(response);
    }
}

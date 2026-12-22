using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the authenticated user to a plan. Idempotent per user + plan:
/// subscribing twice returns the same subscription instead of creating a duplicate.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest?, ClaimsPrincipal, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            async (CreateSubscriptionRequest? request, ClaimsPrincipal user, ISubscriptionBillingService subscriptionBillingService) =>
            {
                return await HandleAsync(request, user, subscriptionBillingService);
            })
           .RequireAuthorization()
           .Produces<CreateSubscriptionResponse>()
           .Produces(StatusCodes.Status400BadRequest)
           .Produces(StatusCodes.Status409Conflict)
           .Produces(422) // Maxio validation error
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest? request, ClaimsPrincipal user, ISubscriptionBillingService subscriptionBillingService)
    {
        var userName = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return SubscriptionEndpointResults.Json(
                StatusCodes.Status401Unauthorized,
                "The access token does not identify a user.");
        }

        try
        {
            var subscription = await subscriptionBillingService.SubscribeAsync(new SubscriptionRequest
            {
                UserKey = userName,
                Email = userName.Contains('@') ? userName : null,
                PlanHandle = request?.PlanHandle,
            });

            var response = new CreateSubscriptionResponse
            {
                Subscription = SubscriptionEndpointMapping.ToDto(subscription)
            };

            return Results.Ok(response);
        }
        catch (Exception ex)
        {
            return SubscriptionEndpointResults.FromBillingException(ex);
        }
    }
}
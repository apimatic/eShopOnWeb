using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the authenticated user to a plan. Ensures a Maxio customer exists for the user
/// (idempotently, keyed by a unique reference), enrolls them in the plan, and confirms the
/// plan, price, state and next billing date back to the caller. Repeating the request returns
/// the user's existing subscription instead of creating a duplicate.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ClaimsPrincipal>
{
    private readonly SubscriptionService _subscriptionService;

    public CreateSubscriptionEndpoint(SubscriptionService subscriptionService)
    {
        _subscriptionService = subscriptionService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            async (CreateSubscriptionRequest? request, ClaimsPrincipal user) =>
            {
                return await HandleAsync(request ?? new CreateSubscriptionRequest(), user);
            })
           .Accepts<CreateSubscriptionRequest>("application/json")
           .Produces<CreateSubscriptionResponse>()
           .RequireAuthorization("JwtAuthenticated")
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ClaimsPrincipal user)
    {
        var username = user.Identity?.Name;
        if (string.IsNullOrEmpty(username))
        {
            return Results.Unauthorized();
        }

        var subscription = await _subscriptionService.SubscribeAsync(username, request.PlanHandle);

        var response = new CreateSubscriptionResponse
        {
            Subscription = subscription
        };

        return Results.Ok(response);
    }
}
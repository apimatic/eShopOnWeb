using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the subscriptions that belong to the authenticated user's Maxio customer.
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, ClaimsPrincipal>
{
    private readonly SubscriptionService _subscriptionService;

    public MySubscriptionsListEndpoint(SubscriptionService subscriptionService)
    {
        _subscriptionService = subscriptionService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            async (ClaimsPrincipal user) =>
            {
                return await HandleAsync(user);
            })
           .Produces<ListMySubscriptionsResponse>()
           .RequireAuthorization("JwtAuthenticated")
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user)
    {
        var username = user.Identity?.Name;
        if (string.IsNullOrEmpty(username))
        {
            return Results.Unauthorized();
        }

        var response = new ListMySubscriptionsResponse();

        var subscriptions = await _subscriptionService.GetMySubscriptionsAsync(username);

        foreach (var subscription in subscriptions)
        {
            response.Subscriptions.Add(subscription);
        }

        return Results.Ok(response);
    }
}
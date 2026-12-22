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
/// List the subscriptions belonging to the authenticated user.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ClaimsPrincipal, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            async (ClaimsPrincipal user, ISubscriptionBillingService subscriptionBillingService) =>
            {
                return await HandleAsync(user, subscriptionBillingService);
            })
           .RequireAuthorization()
           .Produces<MySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, ISubscriptionBillingService subscriptionBillingService)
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
            var subscriptions = await subscriptionBillingService.GetSubscriptionsAsync(userName);

            var response = new MySubscriptionsResponse
            {
                Subscriptions = subscriptions.Select(SubscriptionEndpointMapping.ToDto).ToList()
            };

            return Results.Ok(response);
        }
        catch (Exception ex)
        {
            return SubscriptionEndpointResults.FromBillingException(ex);
        }
    }
}
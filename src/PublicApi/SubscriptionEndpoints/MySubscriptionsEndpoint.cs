using System;
using System.Linq;
using System.Security.Claims;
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
/// Lists the authenticated user's subscriptions (any state, newest first).
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ClaimsPrincipal, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, ISubscriptionBillingService subscriptionBillingService) =>
            {
                return await HandleAsync(user, subscriptionBillingService);
            })
           .Produces<ListMySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, ISubscriptionBillingService subscriptionBillingService)
    {
        var response = new ListMySubscriptionsResponse();

        var userName = SubscriptionEndpointIdentity.GetUserName(user);
        if (string.IsNullOrEmpty(userName))
        {
            // Authenticated, but the token carries no user identity to look up.
            return Results.StatusCode(StatusCodes.Status401Unauthorized);
        }

        var subscriptions = await subscriptionBillingService.GetSubscriptionsAsync(userName);
        response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDtoMapper.Map));

        return Results.Ok(response);
    }
}
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the signed-in user's subscriptions
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, SubscriberIdentity, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal principal, UserManager<ApplicationUser> userManager, ISubscriptionService subscriptions) =>
            {
                var subscriber = await userManager.FindSubscriberAsync(principal);
                return subscriber is null ? Results.Unauthorized() : await HandleAsync(subscriber, subscriptions);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriberIdentity subscriber, ISubscriptionService subscriptions)
    {
        var mine = await subscriptions.ListSubscriptionsAsync(subscriber);

        return Results.Ok(new ListMySubscriptionsResponse
        {
            Subscriptions = mine.Select(SubscriptionDto.From).ToList()
        });
    }
}

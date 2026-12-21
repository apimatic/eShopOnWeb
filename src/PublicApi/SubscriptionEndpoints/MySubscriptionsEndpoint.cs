using System.Linq;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated shopper's subscriptions as held in Maxio.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService subscriptionService, ClaimsPrincipal user, CancellationToken cancellationToken) =>
            {
                var email = SubscriptionIdentity.GetEmail(user);
                if (email is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(email, subscriptionService, cancellationToken);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(string userEmail, ISubscriptionService subscriptionService,
        CancellationToken cancellationToken = default)
    {
        var response = new MySubscriptionsResponse();

        var subscriptions = await subscriptionService.GetSubscriptionsAsync(userEmail, cancellationToken);
        response.Subscriptions.AddRange(subscriptions.Select(SubscribeEndpoint.Map));

        return Results.Ok(response);
    }
}

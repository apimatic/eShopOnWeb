using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the authenticated shopper's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext,
             ISubscriptionBillingService billingService,
             UserManager<ApplicationUser> userManager,
             CancellationToken cancellationToken) =>
            {
                var applicationUser = await SubscriptionEndpointIdentity.ResolveUserAsync(httpContext.User, userManager);
                if (applicationUser is null)
                {
                    return Results.Unauthorized();
                }

                var subscriptions = await billingService.GetSubscriptionsAsync(
                    SubscriptionEndpointIdentity.ToSubscriber(applicationUser),
                    cancellationToken);

                var response = new MySubscriptionsResponse
                {
                    Subscriptions = subscriptions.Select(SubscriptionDto.FromModel).ToList()
                };

                return Results.Ok(response);
            })
            .Produces<MySubscriptionsResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }
}

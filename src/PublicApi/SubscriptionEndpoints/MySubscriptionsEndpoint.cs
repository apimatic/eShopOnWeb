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

public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (
                HttpContext httpContext,
                UserManager<ApplicationUser> userManager,
                ISubscriptionService subscriptionService,
                CancellationToken cancellationToken) =>
            {
                var profile = await SubscriberResolver.ResolveAsync(httpContext.User, userManager);
                var subscriptions = await subscriptionService.GetMySubscriptionsAsync(profile, cancellationToken);

                var response = new ListMySubscriptionsResponse();
                response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.FromModel));
                return Results.Ok(response);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

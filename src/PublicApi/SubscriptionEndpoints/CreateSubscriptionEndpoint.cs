using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (
                CreateSubscriptionRequest request,
                HttpContext httpContext,
                UserManager<ApplicationUser> userManager,
                ISubscriptionService subscriptionService,
                CancellationToken cancellationToken) =>
            {
                var productHandle = request.ResolveProductHandle();
                if (string.IsNullOrWhiteSpace(productHandle))
                {
                    throw new BillingRequestException(400, "A subscription plan handle is required.");
                }

                var profile = await SubscriberResolver.ResolveAsync(httpContext.User, userManager);
                var result = await subscriptionService.SubscribeAsync(profile, productHandle, cancellationToken);

                var response = new CreateSubscriptionResponse
                {
                    Subscription = SubscriptionDto.FromModel(result.Subscription),
                    Created = result.Created
                };

                return result.Created
                    ? Results.Created("/api/my-subscriptions", response)
                    : Results.Ok(response);
            })
            .Accepts<CreateSubscriptionRequest>("application/json")
            .Produces<CreateSubscriptionResponse>(201)
            .Produces<CreateSubscriptionResponse>(200)
            .WithTags("SubscriptionEndpoints");
    }
}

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

public class GetMySubscriptionsEndpoint : IEndpoint<IResult, GetMySubscriptionsRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService subscriptionService) =>
            {
                var userIdentity = SubscriptionIdentity.Resolve(user);
                if (string.IsNullOrWhiteSpace(userIdentity))
                {
                    return Results.Unauthorized();
                }

                var request = new GetMySubscriptionsRequest { UserIdentity = userIdentity };
                return await HandleAsync(request, subscriptionService);
            })
            .Produces<GetMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(GetMySubscriptionsRequest request, ISubscriptionService subscriptionService)
    {
        if (string.IsNullOrWhiteSpace(request.UserIdentity))
        {
            return Results.Unauthorized();
        }

        var subscriptions = await subscriptionService.GetUserSubscriptionsAsync(request.UserIdentity);
        var response = new GetMySubscriptionsResponse(request.CorrelationId())
        {
            CustomerId = subscriptions.FirstOrDefault()?.CustomerId,
            Subscriptions = subscriptions.Select(SubscriptionDto.FromModel).ToList()
        };

        return Results.Ok(response);
    }
}

using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions of the authenticated user, reflecting their account state
/// in Maxio (plan, state, billing period and next billing date).
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (IMaxioSubscriptionService subscriptionService, ClaimsPrincipal user) =>
            {
                var request = new ListMySubscriptionsRequest
                {
                    UserReference = AuthenticatedUser.GetReference(user) ?? string.Empty
                };

                return await HandleAsync(request, subscriptionService);
            })
           .Produces<ListMySubscriptionsResponse>()
           .RequireAuthorization()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, IMaxioSubscriptionService subscriptionService)
    {
        if (string.IsNullOrWhiteSpace(request.UserReference))
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscriptions = await subscriptionService.GetSubscriptionsAsync(request.UserReference);

            var response = new ListMySubscriptionsResponse(request.CorrelationId());
            foreach (var subscription in subscriptions)
            {
                response.Subscriptions.Add(SubscriptionMapper.ToDto(subscription));
            }

            return Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            return MaxioErrorResults.From(ex);
        }
    }
}
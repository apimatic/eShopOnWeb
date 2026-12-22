using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions belonging to the authenticated user, as recorded in Maxio.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionBillingService subscriptionBillingService, ClaimsPrincipal user) =>
            {
                // GET endpoints cannot bind a complex request type (no body inference on GET),
                // so the request is constructed here from the caller's identity.
                var request = new ListMySubscriptionsRequest
                {
                    UserName = UserIdentityResolver.ResolveUserName(user)
                };
                return await HandleAsync(request, subscriptionBillingService);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, ISubscriptionBillingService subscriptionBillingService)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.UserName))
            {
                return Results.Unauthorized();
            }

            var subscriptions = await subscriptionBillingService.GetMySubscriptionsAsync(request.UserName);

            var response = new ListMySubscriptionsResponse(request.CorrelationId())
            {
                Subscriptions = subscriptions.ToList()
            };

            return Results.Ok(response);
        }
        catch (UserNotFoundException)
        {
            // The token is valid but the account no longer exists (e.g. in-memory store was reset).
            return Results.Unauthorized();
        }
        catch (MaxioApiException ex)
        {
            return MaxioErrorResults.FromMaxioException(ex);
        }
    }
}
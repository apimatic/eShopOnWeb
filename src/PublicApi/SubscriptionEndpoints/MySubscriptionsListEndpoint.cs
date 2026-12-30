using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the caller's subscriptions (all states, newest first) with plan, price, state and next billing date.
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ShopperIdentityResolver shoppers, ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var caller = await shoppers.ResolveAsync(user);
                if (caller is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new ListMySubscriptionsRequest(caller, cancellationToken), billing);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags(SubscriptionEndpointTags.Tag);
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, ISubscriptionBillingService billing)
    {
        var response = new ListMySubscriptionsResponse(request.CorrelationId());

        var subscriptions = await billing.GetSubscriptionsAsync(request.Caller, request.CancellationToken);
        response.Subscriptions = subscriptions.ToList();

        return Results.Ok(response);
    }
}

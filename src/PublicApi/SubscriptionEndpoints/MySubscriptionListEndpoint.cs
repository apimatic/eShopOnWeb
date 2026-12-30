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
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated shopper's subscriptions, in any state.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, BillingShopperResolver shoppers, ISubscriptionBillingService billing,
             CancellationToken cancellationToken) =>
            {
                var shopper = await shoppers.ResolveAsync(user);
                if (shopper is null)
                    return Results.Unauthorized();

                return await HandleAsync(new ListMySubscriptionsRequest { Shopper = shopper, CancellationToken = cancellationToken }, billing);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, ISubscriptionBillingService billing)
    {
        var response = new ListMySubscriptionsResponse(request.CorrelationId());

        var list = await billing.ListSubscriptionsAsync(request.Shopper, request.CancellationToken);

        response.Subscriptions.AddRange(list.Subscriptions.Select(SubscriptionDto.From));
        response.IsPartial = list.IsPartial;
        return Results.Ok(response);
    }
}

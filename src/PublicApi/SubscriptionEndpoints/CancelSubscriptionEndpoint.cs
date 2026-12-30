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
/// Cancels one of the authenticated shopper's subscriptions, effective immediately. Repeating it is safe.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingShopperResolver shoppers,
             ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var shopper = await shoppers.ResolveAsync(user);
                if (shopper is null)
                    return Results.Unauthorized();

                return await HandleAsync(
                    new CancelSubscriptionRequest(subscriptionId) { Shopper = shopper, CancellationToken = cancellationToken },
                    billing);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelSubscriptionRequest request, ISubscriptionBillingService billing)
    {
        var response = new SubscriptionResponse(request.CorrelationId());

        var subscription = await billing.CancelAsync(request.Shopper, request.SubscriptionId, request.CancellationToken);

        response.Subscription = SubscriptionDto.From(subscription);
        return Results.Ok(response);
    }
}

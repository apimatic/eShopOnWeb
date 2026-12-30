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
/// Cancels one of the caller's subscriptions immediately. Canceling an already-canceled subscription returns it.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ShopperIdentityResolver shoppers,
                ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var caller = await shoppers.ResolveAsync(user);
                if (caller is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new CancelSubscriptionRequest(caller, subscriptionId, cancellationToken), billing);
            })
            .Produces<SubscriptionResponse>()
            .Produces<BillingErrorDetails>(StatusCodes.Status404NotFound)
            .Produces<BillingErrorDetails>(StatusCodes.Status422UnprocessableEntity)
            .Produces<BillingErrorDetails>(StatusCodes.Status504GatewayTimeout)
            .WithTags(SubscriptionEndpointTags.Tag);
    }

    public async Task<IResult> HandleAsync(CancelSubscriptionRequest request, ISubscriptionBillingService billing)
    {
        var response = new SubscriptionResponse(request.CorrelationId());

        response.Subscription = await billing.CancelAsync(request.Caller, request.SubscriptionId, request.CancellationToken);

        return Results.Ok(response);
    }
}

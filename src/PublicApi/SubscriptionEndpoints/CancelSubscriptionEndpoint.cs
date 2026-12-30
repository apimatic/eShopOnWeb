using System.Security.Claims;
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
/// Cancels one of the calling shopper's subscriptions immediately (idempotent)
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, ShopperContext, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ShopperBillingIdentity identity, ISubscriptionBillingService billing, HttpContext httpContext) =>
            {
                var shopper = await ShopperContext.ResolveAsync(user, identity, httpContext);
                return shopper is null ? Results.Unauthorized() : await HandleAsync(new CancelSubscriptionRequest(subscriptionId), shopper, billing);
            })
            .Produces<CancelSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelSubscriptionRequest request, ShopperContext shopper, ISubscriptionBillingService billing)
    {
        var response = new CancelSubscriptionResponse(request.CorrelationId());
        var subscription = await billing.CancelAsync(shopper.Customer, request.SubscriptionId, shopper.RequestAborted);
        response.Subscription = SubscriptionDto.From(subscription);
        return Results.Ok(response);
    }
}

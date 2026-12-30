using System.Security.Claims;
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
/// Cancels one of the shopper's subscriptions immediately. Idempotent: cancelling a canceled subscription succeeds.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionBillingService billing) =>
            {
                var request = new CancelSubscriptionRequest(subscriptionId);
                if (!request.TryBindShopper(user)) return Results.Unauthorized();
                return await HandleAsync(request, billing);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelSubscriptionRequest request, ISubscriptionBillingService billing)
    {
        var response = new SubscriptionResponse(request.CorrelationId());

        var subscription = await billing.CancelAsync(request.UserName, request.SubscriptionId);
        response.Subscription = SubscriptionDto.From(subscription);

        return Results.Ok(response);
    }
}

public class CancelSubscriptionRequest : ShopperRequest
{
    public CancelSubscriptionRequest(int subscriptionId)
    {
        SubscriptionId = subscriptionId;
    }

    public int SubscriptionId { get; init; }
}

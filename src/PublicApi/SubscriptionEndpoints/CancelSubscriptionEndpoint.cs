using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancels one of the calling shopper's subscriptions immediately. Canceling an already-canceled subscription succeeds.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, IBillingCustomerResolver customers,
                ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var caller = await customers.ResolveAsync(user);
                return await HandleAsync(new CancelSubscriptionRequest(subscriptionId, caller, cancellationToken), billing);
            })
            .Produces<CancelSubscriptionResponse>()
            .Produces<ErrorDetails>(StatusCodes.Status404NotFound)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelSubscriptionRequest request, ISubscriptionBillingService billing)
    {
        var response = new CancelSubscriptionResponse(request.CorrelationId());

        var subscription = await billing.CancelAsync(request.Caller, request.SubscriptionId, request.CancellationToken);
        response.Subscription = SubscriptionDto.From(subscription);
        return Results.Ok(response);
    }
}

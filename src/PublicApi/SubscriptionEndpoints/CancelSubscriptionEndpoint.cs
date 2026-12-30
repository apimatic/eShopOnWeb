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
/// Cancels one of the authenticated shopper's subscriptions immediately
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, BillingCustomerResolver customers,
             ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(subscriptionId, user, customers, billing, cancellationToken);
            })
            .Produces<SubscriptionResponse>()
            .Produces<SubscriptionErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<SubscriptionErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .Produces<SubscriptionErrorResponse>(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, BillingCustomerResolver customers,
        ISubscriptionBillingService billing, CancellationToken cancellationToken)
    {
        var response = new SubscriptionResponse();

        var customer = await customers.ResolveAsync(user);
        if (customer is null)
            return Results.Unauthorized();

        var subscription = await billing.CancelAsync(customer, subscriptionId, cancellationToken);
        response.Subscription = SubscriptionDto.From(subscription);
        return Results.Ok(response);
    }
}

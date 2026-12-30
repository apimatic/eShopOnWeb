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
/// Lists the authenticated shopper's subscriptions (newest first)
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, BillingCustomerResolver customers, ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(user, customers, billing, cancellationToken);
            })
            .Produces<ListMySubscriptionsResponse>()
            .Produces<SubscriptionErrorResponse>(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, BillingCustomerResolver customers,
        ISubscriptionBillingService billing, CancellationToken cancellationToken)
    {
        var response = new ListMySubscriptionsResponse();

        var customer = await customers.ResolveAsync(user);
        if (customer is null)
            return Results.Unauthorized();

        var subscriptions = await billing.ListMySubscriptionsAsync(customer, cancellationToken);
        response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.From));
        return Results.Ok(response);
    }
}

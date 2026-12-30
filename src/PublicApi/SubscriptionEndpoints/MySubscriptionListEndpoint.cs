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
/// Lists the calling shopper's subscriptions to this store's plans, in every state, newest first.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, BillingCustomerIdentity, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ShopperIdentityResolver identities, ISubscriptionBillingService billing,
             CancellationToken cancellationToken) =>
            {
                var shopper = await identities.ResolveAsync(user);
                if (shopper is null)
                    return Results.Unauthorized();
                return await HandleAsync(shopper, billing, cancellationToken);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(BillingCustomerIdentity shopper, ISubscriptionBillingService billing)
        => HandleAsync(shopper, billing, CancellationToken.None);

    public async Task<IResult> HandleAsync(BillingCustomerIdentity shopper, ISubscriptionBillingService billing,
        CancellationToken cancellationToken)
    {
        var response = new ListMySubscriptionsResponse();

        var subscriptions = await billing.GetSubscriptionsAsync(shopper, cancellationToken);
        response.Subscriptions = subscriptions.Select(s => s.ToDto()).ToList();

        return Results.Ok(response);
    }
}

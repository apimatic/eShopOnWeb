using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Shows one of the signed-in shopper's subscriptions, including whether it is paid
/// </summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
            {
                var dto = await billing.GetSubscription(BuyerId.From(user), subscriptionId, ct);
                return Results.Ok(new SubscriptionDetailResponse { Subscription = dto });
            })
            .Produces<SubscriptionDetailResponse>()
            .WithTags("BillingEndpoints");
    }
}

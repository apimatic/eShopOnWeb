using System.Linq;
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
/// Lists the calling shopper's subscriptions
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, ShopperContext, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ShopperBillingIdentity identity, ISubscriptionBillingService billing, HttpContext httpContext) =>
            {
                var shopper = await ShopperContext.ResolveAsync(user, identity, httpContext);
                return shopper is null ? Results.Unauthorized() : await HandleAsync(shopper, billing);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ShopperContext shopper, ISubscriptionBillingService billing)
    {
        var response = new ListMySubscriptionsResponse();
        var list = await billing.ListSubscriptionsAsync(shopper.Customer, shopper.RequestAborted);
        response.Subscriptions.AddRange(list.Subscriptions.Select(SubscriptionDto.From));
        response.IsTruncated = list.IsTruncated;
        return Results.Ok(response);
    }
}

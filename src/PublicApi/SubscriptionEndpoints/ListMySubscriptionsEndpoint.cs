using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions held by the authenticated shopper
/// </summary>
/// <remarks>
/// Reads straight from the billing system, which is the system of record. A shopper who has
/// never subscribed gets an empty list rather than an error.
/// </remarks>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionService, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService subscriptionService, HttpContext httpContext) =>
            {
                return await HandleAsync(subscriptionService, httpContext);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService, HttpContext httpContext)
    {
        var response = new ListMySubscriptionsResponse();

        var customer = SubscriptionCustomerFactory.FromPrincipal(httpContext.User);

        var subscriptions = await subscriptionService.GetSubscriptionsAsync(customer);

        foreach (var subscription in subscriptions)
        {
            response.Subscriptions.Add(subscription.ToDto());
        }

        return Results.Ok(response);
    }
}
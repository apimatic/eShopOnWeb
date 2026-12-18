using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated shopper's Maxio subscriptions.
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, HttpContext, SubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext httpContext, SubscriptionBillingService billingService) =>
            {
                return await HandleAsync(httpContext, billingService);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext httpContext, SubscriptionBillingService billingService)
    {
        var username = httpContext.GetUserName();
        if (string.IsNullOrWhiteSpace(username))
        {
            return Results.Unauthorized();
        }

        var result = await billingService.GetMySubscriptionsAsync(username, httpContext.RequestAborted);
        var response = new ListMySubscriptionsResponse
        {
            Customer = result.Customer
        };
        response.Subscriptions.AddRange(result.Subscriptions);
        return Results.Ok(response);
    }
}

using System.Linq;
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
/// Lists the signed-in shopper's subscriptions (all states, newest first). Never creates a Maxio customer.
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, HttpContext, SubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, SubscriptionBillingService billing) =>
            {
                return await HandleAsync(httpContext, billing);
            })
            .Produces<ListMySubscriptionsResponse>()
            .Produces<BillingErrorResponse>(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(HttpContext httpContext, SubscriptionBillingService billing) =>
        BillingResults.Guard(httpContext, async () =>
        {
            var subscriptions = await billing.GetMySubscriptionsAsync(httpContext.User, httpContext.RequestAborted);
            var response = new ListMySubscriptionsResponse();
            response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.From));
            return Results.Ok(response);
        });
}

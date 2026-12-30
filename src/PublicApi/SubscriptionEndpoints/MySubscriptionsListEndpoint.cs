using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the calling shopper's subscriptions (every state) with plan, price, state and next billing date.
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, MySubscriptionsQuery, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal principal, UserManager<ApplicationUser> users, ISubscriptionBillingService billing, HttpContext httpContext) =>
            {
                var subscriber = await SubscriberResolver.ResolveAsync(principal, users);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }
                return await HandleAsync(new MySubscriptionsQuery(subscriber, httpContext.RequestAborted), billing);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MySubscriptionsQuery query, ISubscriptionBillingService billing)
    {
        var response = new ListMySubscriptionsResponse();

        var list = await billing.ListSubscriptionsAsync(query.Subscriber, query.RequestAborted);

        response.Subscriptions.AddRange(list.Subscriptions);
        response.Truncated = list.Truncated;
        return Results.Ok(response);
    }
}

using System.Linq;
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
/// Lists the authenticated shopper's subscriptions, read live from Maxio: state and next billing date change on
/// Maxio's own schedule (renewals, dunning), so they are never served from a local copy.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, ISubscriptionService subscriptionService) =>
            {
                return await HandleAsync(httpContext, subscriptionService);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext httpContext, ISubscriptionService subscriptionService)
    {
        var response = new ListMySubscriptionsResponse();

        var caller = await SubscriberIdentity.ResolveAsync(httpContext);
        if (caller is null)
        {
            return Results.Unauthorized();
        }

        var result = await subscriptionService.GetMySubscriptionsAsync(caller.UserName, httpContext.RequestAborted);

        response.Subscriptions.AddRange(result.Subscriptions.Select(SubscriptionDto.From));
        response.HasPendingEnrollment = result.HasPendingEnrollment;
        return Results.Ok(response);
    }
}

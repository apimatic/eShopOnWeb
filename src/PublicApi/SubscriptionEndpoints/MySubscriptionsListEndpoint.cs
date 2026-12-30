using System.Linq;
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
/// Lists the calling user's subscriptions, in every state, as recorded by the billing provider.
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, HttpContext, UserManager<ApplicationUser>>
{
    private readonly ISubscriptionBillingService _billing;

    public MySubscriptionsListEndpoint(ISubscriptionBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, UserManager<ApplicationUser> userManager) =>
            {
                return await HandleAsync(httpContext, userManager);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext httpContext, UserManager<ApplicationUser> userManager)
    {
        var subscriber = await SubscriberResolver.ResolveAsync(httpContext.User, userManager);
        if (subscriber is null)
        {
            return Results.Unauthorized();
        }

        var response = new ListMySubscriptionsResponse();
        var result = await _billing.ListSubscriptionsAsync(subscriber, httpContext.RequestAborted);

        response.Subscriptions.AddRange(result.Subscriptions.Select(SubscriptionDto.From));
        response.Truncated = result.Truncated;
        return Results.Ok(response);
    }
}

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
/// Lists the calling shopper's subscriptions.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, Subscriber, CancellationToken>
{
    private readonly ISubscriptionBillingService _billing;

    public MySubscriptionListEndpoint(ISubscriptionBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriberResolver subscribers, CancellationToken cancellationToken) =>
            {
                var subscriber = await subscribers.ResolveAsync(user);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(subscriber, cancellationToken);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var response = new ListMySubscriptionsResponse();

        var list = await _billing.ListSubscriptionsAsync(subscriber, cancellationToken);
        response.Subscriptions.AddRange(list.Subscriptions.Select(SubscriptionDto.From));
        response.Truncated = list.Truncated;

        return Results.Ok(response);
    }
}

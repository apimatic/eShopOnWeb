using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record ListMySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> Subscriptions);

public class ListMySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionServices, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", HandleAsync)
            .Produces<ListMySubscriptionsResponse>()
            .WithSubscriptionDefaults();
    }

    public async Task<IResult> HandleAsync([AsParameters] SubscriptionServices services, HttpContext context)
    {
        var user = await services.Users.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var subscriptions = await services.Billing.ListSubscriptionsAsync(user.Id, context.RequestAborted);
        return Results.Ok(new ListMySubscriptionsResponse(subscriptions));
    }
}

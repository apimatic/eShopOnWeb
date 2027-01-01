using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class ListMySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, UserManager<ApplicationUser>, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", HandleAsync)
            .RequireAuthorization(SubscriptionAuthentication.Policy)
            .AddEndpointFilter<SubscriptionEndpointFilter>()
            .Produces<IReadOnlyList<SubscriptionDto>>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(HttpContext context, UserManager<ApplicationUser> users, SubscriptionService subscriptions)
    {
        var user = await users.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        return Results.Ok(await subscriptions.GetSubscriptionsAsync(user.Id, context.RequestAborted));
    }
}

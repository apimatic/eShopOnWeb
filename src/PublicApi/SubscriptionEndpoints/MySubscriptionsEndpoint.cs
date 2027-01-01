using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext>
{
    private readonly PublicApiUserResolver _userResolver;
    private readonly ISubscriptionService _subscriptionService;

    public MySubscriptionsEndpoint(PublicApiUserResolver userResolver, ISubscriptionService subscriptionService)
    {
        _userResolver = userResolver;
        _subscriptionService = subscriptionService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (HttpContext context, CancellationToken cancellationToken) =>
                await HandleAsync(context, cancellationToken))
            .RequireAuthorization()
            .Produces<SubscriptionResponse[]>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(HttpContext context) => HandleAsync(context, CancellationToken.None);

    private async Task<IResult> HandleAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var user = await _userResolver.ResolveAsync(context.User);
        if (user == null)
        {
            return Results.Unauthorized();
        }

        var subscriptions = await _subscriptionService.GetMySubscriptionsAsync(user, cancellationToken);
        return Results.Ok(subscriptions);
    }
}

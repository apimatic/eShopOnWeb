using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Subscription;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext>
{
    private readonly IMaxioSubscriptionService _subscriptionService;

    public MySubscriptionsEndpoint(IMaxioSubscriptionService subscriptionService)
    {
        _subscriptionService = subscriptionService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            (System.Func<HttpContext, Task<IResult>>)(async context => await HandleAsync(context)))
            .RequireAuthorization()
            .Produces<MySubscriptionsResponse>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints")
            .WithName("ListMySubscriptions")
            .WithDisplayName("List my subscriptions");
    }

    public async Task<IResult> HandleAsync(HttpContext context)
    {
        var userIdentifier = context.User.GetUserIdentifier();
        if (string.IsNullOrWhiteSpace(userIdentifier))
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscriptions = await _subscriptionService.GetUserSubscriptionsAsync(userIdentifier, context.RequestAborted);
            var response = new MySubscriptionsResponse();
            response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.FromModel));
            return Results.Ok(response);
        }
        catch (System.Exception ex) when (SubscriptionEndpointHelpers.IsKnownSubscriptionException(ex))
        {
            return SubscriptionEndpointHelpers.FromException(ex);
        }
    }
}

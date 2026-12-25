using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, SubscriptionApiContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (SubscriptionApiContext context) =>
                await HandleAsync(new MySubscriptionsRequest(), context))
            .RequireAuthorization()
            .Produces<MySubscriptionDto[]>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MySubscriptionsRequest request, SubscriptionApiContext context)
    {
        var user = await context.GetCurrentUserAsync();
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscriptions = await context.Subscriptions.GetMySubscriptionsAsync(user, context.CancellationToken);
            return Results.Ok(subscriptions);
        }
        catch (MaxioApiException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "Billing service unavailable",
                detail: "Subscriptions could not be loaded from the billing provider.");
        }
        catch (System.InvalidOperationException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Subscription billing is not configured");
        }
    }
}

public sealed class MySubscriptionsRequest
{
}

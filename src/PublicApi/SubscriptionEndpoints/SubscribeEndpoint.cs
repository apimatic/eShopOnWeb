using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionApiContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (SubscribeRequest request, SubscriptionApiContext context) =>
                await HandleAsync(request, context))
            .RequireAuthorization()
            .Produces<MySubscriptionDto>(StatusCodes.Status201Created)
            .Produces<MySubscriptionDto>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionApiContext context)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "A plan handle is required.");
        }

        var user = await context.GetCurrentUserAsync();
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var (subscription, created) = await context.Subscriptions.SubscribeAsync(user, request.PlanHandle, context.CancellationToken);
            return created
                ? Results.Created("/api/my-subscriptions", subscription)
                : Results.Ok(subscription);
        }
        catch (SubscriptionPlanNotFoundException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Subscription plan not found.");
        }
        catch (MaxioApiException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "Billing service unavailable",
                detail: "The subscription could not be confirmed with the billing provider.");
        }
        catch (System.InvalidOperationException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Subscription billing is not configured");
        }
    }
}

public sealed class SubscribeRequest
{
    public string PlanHandle { get; init; } = string.Empty;
}

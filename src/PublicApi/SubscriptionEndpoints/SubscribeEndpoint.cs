using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions", HandleAsync)
            .RequireAuthorization(SubscriptionRoutes.RequireBearer())
            .WithName("CreateSubscription")
            .WithTags("Subscriptions")
            .Produces<SubscriptionDetails>(StatusCodes.Status201Created)
            .Produces<SubscriptionDetails>();

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context) =>
        SubscriptionRoutes.ExecuteAsync(context, async (billing, user, ct) =>
        {
            var handle = request.PlanHandle?.Trim();
            if (string.IsNullOrEmpty(handle) || handle.Length > 255)
            {
                return Results.Problem(statusCode: 400, title: "Supply a valid planHandle.");
            }

            var (subscription, created) = await billing.SubscribeAsync(user, handle, ct);
            return created
                ? Results.Json(subscription, statusCode: StatusCodes.Status201Created)
                : Results.Ok(subscription);
        });
}

using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        BillingEndpointFilter.Configure(app.MapPost("api/subscriptions",
            (SubscribeRequest request, HttpContext context, MaxioBillingService billing) =>
                HandleAsync(request, context, billing)))
            .Produces<SubscriptionDetails>(StatusCodes.Status201Created)
            .Produces<SubscriptionDetails>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

    public async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, MaxioBillingService billing)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "A plan handle is required.");
        }

        var user = await billing.GetAccountAsync(context.User);
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Add an email address to your account before subscribing.");
        }

        var (subscription, created) = await billing.SubscribeAsync(user, request.PlanHandle, context.RequestAborted);
        return created
            ? Results.Json(subscription, statusCode: StatusCodes.Status201Created)
            : Results.Ok(subscription);
    }
}

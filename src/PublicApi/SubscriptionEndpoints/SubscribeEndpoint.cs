using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionEndpointServices>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                async (SubscribeRequest request, SubscriptionEndpointServices services,
                    HttpContext context, CancellationToken cancellationToken) =>
                    await HandleAsync(request, services, context, cancellationToken))
            .RequireAuthorization()
            .Produces<SubscriptionResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionEndpointServices services) =>
        HandleAsync(request, services, null, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        SubscribeRequest request,
        SubscriptionEndpointServices services,
        HttpContext? context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 255)
        {
            return Results.BadRequest(new { error = "Provide a valid planHandle." });
        }

        try
        {
            var shopper = await services.ShopperResolver.ResolveAsync(
                services.HttpContextAccessor.HttpContext?.User
                    ?? throw new SubscriptionBillingException(401, "Sign in to use subscriptions."));
            var subscription = await services.Billing.SubscribeAsync(shopper, request.PlanHandle, cancellationToken);
            return Results.Ok(subscription);
        }
        catch (SubscriptionBillingException exception)
        {
            return SubscriptionEndpointResults.Problem(exception, context);
        }
    }
}

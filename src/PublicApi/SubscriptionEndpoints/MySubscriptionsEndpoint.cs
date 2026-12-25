using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionEndpointServices>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
                async (SubscriptionEndpointServices services, HttpContext context, CancellationToken cancellationToken) =>
                    await HandleAsync(services, context, cancellationToken))
            .RequireAuthorization()
            .Produces<MySubscriptionsResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionEndpointServices services) =>
        HandleAsync(services, null, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        SubscriptionEndpointServices services,
        HttpContext? context,
        CancellationToken cancellationToken)
    {
        try
        {
            var shopper = await services.ShopperResolver.ResolveAsync(
                services.HttpContextAccessor.HttpContext?.User
                    ?? throw new SubscriptionBillingException(401, "Sign in to use subscriptions."));
            return Results.Ok(await services.Billing.GetMySubscriptionsAsync(shopper, cancellationToken));
        }
        catch (SubscriptionBillingException exception)
        {
            return SubscriptionEndpointResults.Problem(exception, context);
        }
    }
}

using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
                async (SubscriptionBillingService billing, HttpContext context, CancellationToken cancellationToken) =>
                    await HandleAsync(billing, context, cancellationToken))
            .RequireAuthorization()
            .Produces<SubscriptionPlansResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionBillingService billing) =>
        HandleAsync(billing, null, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        SubscriptionBillingService billing,
        HttpContext? context,
        CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await billing.GetPlansAsync(cancellationToken));
        }
        catch (SubscriptionBillingException exception)
        {
            return SubscriptionEndpointResults.Problem(exception, context);
        }
    }
}

using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, MaxioSubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (MaxioSubscriptionBillingService service, HttpContext context) =>
            await HandleAsync(service, context.RequestAborted))
            .RequireAuthorization()
            .Produces<SubscriptionPlansResponse>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(MaxioSubscriptionBillingService service) =>
        HandleAsync(service, CancellationToken.None);

    private static async Task<IResult> HandleAsync(
        MaxioSubscriptionBillingService service,
        CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await service.GetPlansAsync(cancellationToken));
        }
        catch (SubscriptionBillingUnavailableException exception)
        {
            return Results.Problem(
                title: "Subscription plans are temporarily unavailable.",
                detail: exception.Message,
                statusCode: StatusCodes.Status502BadGateway);
        }
        catch (SdkException)
        {
            return Results.Problem(
                title: "Subscription plans are temporarily unavailable.",
                statusCode: StatusCodes.Status502BadGateway);
        }
    }
}

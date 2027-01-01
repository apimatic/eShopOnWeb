using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionEndpointServices>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (SubscriptionEndpointServices services) =>
            await HandleAsync(services))
            .RequireAuthorization()
            .Produces<SubscriptionPlanDto[]>(StatusCodes.Status200OK)
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(SubscriptionEndpointServices services)
    {
        var cancellationToken = services.CancellationToken;
        try
        {
            return Results.Ok(await services.SubscriptionService.ListPlansAsync(cancellationToken));
        }
        catch (System.OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (System.Exception exception)
        {
            return SubscriptionEndpointResults.FromException(exception, cancellationToken);
        }
    }
}

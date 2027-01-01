using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPlansRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (ISubscriptionBillingService service, CancellationToken cancellationToken) =>
            await HandleAsync(new SubscriptionPlansRequest(cancellationToken), service))
            .RequireAuthorization("MaxioJwt")
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionPlansRequest request, ISubscriptionBillingService service)
    {
        try
        {
            return Results.Ok(await service.GetPlansAsync(request.CancellationToken));
        }
        catch (System.Exception exception) when (SubscriptionEndpointErrors.IsHandled(exception))
        {
            return SubscriptionEndpointErrors.ToResult(exception);
        }
    }
}

public sealed record SubscriptionPlansRequest(CancellationToken CancellationToken);

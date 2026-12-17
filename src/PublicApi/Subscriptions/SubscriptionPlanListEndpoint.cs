using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class SubscriptionPlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
                async (ISubscriptionBillingService service, CancellationToken cancellationToken) =>
                    await HandleAsync(service, cancellationToken))
            .RequireAuthorization()
            .Produces<SubscriptionPlanListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        ISubscriptionBillingService service,
        CancellationToken cancellationToken = default)
    {
        var correlationId = Guid.NewGuid();
        try
        {
            var catalog = await service.GetPlansAsync(cancellationToken);
            var response = new SubscriptionPlanListResponse(correlationId)
            {
                ProductFamilyHandle = catalog.ProductFamilyHandle,
                ProductFamilyName = catalog.ProductFamilyName,
                Plans = catalog.Plans.ToList(),
                Truncated = catalog.Truncated,
                LastPage = catalog.LastPage
            };

            return Results.Ok(response);
        }
        catch (SubscriptionBillingException exception)
        {
            return SubscriptionEndpointResults.FromException(exception, correlationId);
        }
    }
}

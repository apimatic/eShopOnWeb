using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans on offer (the products of the configured Maxio product family).
/// </summary>
public class SubscriptionPlansListEndpoint : IEndpoint<IResult, ListSubscriptionPlansRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new ListSubscriptionPlansRequest(cancellationToken), billing);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .Produces<BillingErrorDetails>(StatusCodes.Status503ServiceUnavailable)
            .WithTags(SubscriptionEndpointTags.Tag);
    }

    public async Task<IResult> HandleAsync(ListSubscriptionPlansRequest request, ISubscriptionBillingService billing)
    {
        var response = new ListSubscriptionPlansResponse(request.CorrelationId());

        var catalog = await billing.GetPlansAsync(request.CancellationToken);
        response.Plans = catalog.Plans.ToList();
        response.IsComplete = catalog.IsComplete;

        return Results.Ok(response);
    }
}

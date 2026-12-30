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
/// Lists the subscription plans offered (the products of the configured Maxio product family)
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, ListSubscriptionPlansRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionBillingService billing, CancellationToken requestAborted) =>
            {
                return await HandleAsync(new ListSubscriptionPlansRequest { RequestAborted = requestAborted }, billing);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListSubscriptionPlansRequest request, ISubscriptionBillingService billing)
    {
        var response = new ListSubscriptionPlansResponse(request.CorrelationId());

        var catalog = await billing.ListPlansAsync(request.RequestAborted);
        response.Plans.AddRange(catalog.Plans.Select(SubscriptionPlanDto.From));
        response.Truncated = catalog.Truncated;

        return Results.Ok(response);
    }
}

public class ListSubscriptionPlansRequest : BaseRequest
{
    public CancellationToken RequestAborted { get; init; }
}

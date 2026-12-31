using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the subscription plans on offer
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, CancellationToken, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(cancellationToken, subscriptionService);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancellationToken cancellationToken, ISubscriptionService subscriptionService)
    {
        var response = new ListSubscriptionPlansResponse();

        var catalog = await subscriptionService.GetPlansAsync(cancellationToken);

        response.Plans.AddRange(catalog.Plans.OrderBy(p => p.PriceInCents).Select(SubscriptionPlanDto.From));
        response.Truncated = catalog.Truncated;

        return Results.Ok(response);
    }
}

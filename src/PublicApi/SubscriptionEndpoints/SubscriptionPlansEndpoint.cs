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
/// Lists the recurring-subscription plans available to shoppers.
/// </summary>
public class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPlansRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(
                    new SubscriptionPlansRequest { CancellationToken = cancellationToken },
                    subscriptionService);
            })
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionPlansRequest request, ISubscriptionService subscriptionService)
    {
        var response = new SubscriptionPlansResponse(request.CorrelationId());
        var plans = await subscriptionService.GetAvailablePlansAsync(request.CancellationToken);

        response.Plans = plans
            .Select((plan, index) => SubscriptionPlanDto.FromPlan(plan, isDefault: index == 0))
            .ToList();

        return Results.Ok(response);
    }
}

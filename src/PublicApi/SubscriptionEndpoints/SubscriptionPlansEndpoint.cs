using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the recurring subscription plans available in the configured Maxio
/// product family.
/// </summary>
public class SubscriptionPlansEndpoint
    : IEndpoint<IResult, SubscriptionPlansRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService subscriptionService) =>
            {
                return await HandleAsync(new SubscriptionPlansRequest(), subscriptionService);
            })
            .Produces<SubscriptionPlansResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        SubscriptionPlansRequest request, ISubscriptionService subscriptionService)
    {
        var plans = await subscriptionService.GetPlansAsync(default);
        var response = new SubscriptionPlansResponse(request.CorrelationId())
        {
            Plans = plans.ToList()
        };

        return Results.Ok(response);
    }
}
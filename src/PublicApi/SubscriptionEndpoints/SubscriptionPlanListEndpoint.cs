using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans offered by the configured Maxio product family
/// (Maxio:ProductFamilyHandle), walking all pages so the answer is never truncated.
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, MaxioPlanService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioPlanService planService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(planService, cancellationToken);
            })
           .Produces<ListSubscriptionPlansResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    /// <summary>IEndpoint member — the route lambda calls the overload below with request cancellation.</summary>
    public Task<IResult> HandleAsync(MaxioPlanService planService) => HandleAsync(planService, CancellationToken.None);

    public async Task<IResult> HandleAsync(MaxioPlanService planService, CancellationToken cancellationToken)
    {
        var response = new ListSubscriptionPlansResponse();

        var plans = await planService.ListPlansAsync(response.CorrelationId(), cancellationToken);

        response.SubscriptionPlans.AddRange(plans);

        return Results.Ok(response);
    }
}
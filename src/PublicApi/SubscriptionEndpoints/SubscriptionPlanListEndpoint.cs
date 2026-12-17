using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists subscription plans available in the configured Maxio product family
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionBillingService subscriptionBillingService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(subscriptionBillingService, cancellationToken);
            })
            .Produces<SubscriptionPlanListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(
        ISubscriptionBillingService subscriptionBillingService)
    {
        return HandleAsync(subscriptionBillingService, CancellationToken.None);
    }

    public async Task<IResult> HandleAsync(
        ISubscriptionBillingService subscriptionBillingService,
        CancellationToken cancellationToken)
    {
        var response = new SubscriptionPlanListResponse();
        var plans = await subscriptionBillingService.GetPlansAsync(cancellationToken);

        response.Plans.AddRange(plans.Select(SubscriptionPlanListResponse.MapPlan));

        return Results.Ok(response);
    }
}

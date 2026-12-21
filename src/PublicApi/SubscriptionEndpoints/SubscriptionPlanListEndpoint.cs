using System.Linq;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the plans available in the configured Maxio product family.
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, SubscriptionPlanListRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, ISubscriptionBillingService billing) =>
            {
                var request = new SubscriptionPlanListRequest
                {
                    CallerName = context.User.Identity?.Name,
                    HttpRequestAborted = context.RequestAborted
                };
                return await HandleAsync(request, billing);
            })
            .Produces<SubscriptionPlanListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        SubscriptionPlanListRequest request, ISubscriptionBillingService billing)
    {
        var catalog = await billing.GetPlansAsync(request.HttpRequestAborted);
        var response = new SubscriptionPlanListResponse(request.CorrelationId())
        {
            Plans = catalog.Plans
                .Select(plan => new SubscriptionPlanDto(
                    plan.Handle, plan.Name, plan.PriceInCents, plan.Price, plan.Interval, plan.IntervalUnit))
                .ToList(),
            Truncated = catalog.Truncated
        };

        return Results.Ok(response);
    }
}

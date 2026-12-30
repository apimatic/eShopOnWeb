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
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, HttpContext, SubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, SubscriptionBillingService billing) =>
            {
                return await HandleAsync(httpContext, billing);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .Produces<BillingErrorResponse>(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(HttpContext httpContext, SubscriptionBillingService billing) =>
        BillingResults.Guard(httpContext, async () =>
        {
            var catalog = await billing.GetPlansAsync(httpContext.RequestAborted);
            var response = new ListSubscriptionPlansResponse
            {
                Truncated = catalog.Truncated,
            };
            response.Plans.AddRange(catalog.Plans.Select(SubscriptionPlanDto.From));
            return Results.Ok(response);
        });
}

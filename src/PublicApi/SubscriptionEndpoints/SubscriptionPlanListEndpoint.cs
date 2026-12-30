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
/// Lists the subscription plans shoppers can subscribe to
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, CancellationToken, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionBillingService billing, HttpContext httpContext) =>
            {
                return await HandleAsync(httpContext.RequestAborted, billing);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancellationToken requestAborted, ISubscriptionBillingService billing)
    {
        var response = new ListSubscriptionPlansResponse();
        var catalog = await billing.ListPlansAsync(requestAborted);
        response.Plans.AddRange(catalog.Plans.Select(SubscriptionPlanDto.From));
        response.IsTruncated = catalog.IsTruncated;
        return Results.Ok(response);
    }
}

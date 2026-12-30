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
/// Lists the subscription plans this shop offers (the configured Maxio product family's products).
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, HttpContext, IPlanCatalog>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IPlanCatalog planCatalog) =>
            {
                return await HandleAsync(httpContext, planCatalog);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext httpContext, IPlanCatalog planCatalog)
    {
        var response = new ListSubscriptionPlansResponse();
        var catalog = await planCatalog.GetAsync(httpContext.RequestAborted);
        response.Plans.AddRange(catalog.Plans);
        response.IsComplete = catalog.IsComplete;
        return Results.Ok(response);
    }
}

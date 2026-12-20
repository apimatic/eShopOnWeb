using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the plans offered by the configured Maxio product family.</summary>
public class ListSubscriptionPlansEndpoint(IHttpContextAccessor accessor)
    : IEndpoint<IResult, MaxioPlanCatalog>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioPlanCatalog catalog, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(catalog);
            })
            .Produces<SubscriptionPlanListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioPlanCatalog catalog)
    {
        var response = new SubscriptionPlanListResponse(Guid.NewGuid());
        var result = await catalog.ListAsync(accessor.HttpContext?.RequestAborted ?? CancellationToken.None);
        response.Plans.AddRange(result.Plans);
        response.Truncated = result.Truncated;
        return Results.Ok(response);
    }
}

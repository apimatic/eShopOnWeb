using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the subscription plans on offer</summary>
public class SubscriptionPlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ISubscriptionService service) =>
            {
                return await HandleAsync(new ListSubscriptionPlansRequest(), service, http.RequestAborted);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private async Task<IResult> HandleAsync(ListSubscriptionPlansRequest request, ISubscriptionService service, System.Threading.CancellationToken ct)
    {
        var listing = await service.ListPlansAsync(ct);
        return Results.Ok(new ListSubscriptionPlansResponse(request.CorrelationId())
        {
            Plans = listing.Plans,
            IsComplete = listing.IsComplete
        });
    }
}

using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans on offer (the configured Maxio product family)
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionRequest, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioSubscriptionService service, System.Threading.CancellationToken ct) =>
            {
                return await SubscriptionSupport.Run(() =>
                    HandleAsync(new SubscriptionRequest { RequestAborted = ct }, service));
            })
            .Produces<ListPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionRequest request, MaxioSubscriptionService service)
    {
        var result = await service.ListPlansAsync(request.RequestAborted);
        return Results.Ok(new ListPlansResponse(request.CorrelationId())
        {
            Plans = result.Plans.ToList(),
            Truncated = result.Truncated,
        });
    }
}

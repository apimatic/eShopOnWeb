using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Lists the subscription plans offered by the configured Maxio product family.
/// </summary>
public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPlansRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) =>
            {
                return await HandleAsync(new SubscriptionPlansRequest(ct), service);
            })
            .Produces<SubscriptionPlansResponse>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(SubscriptionPlansRequest request, ISubscriptionService service)
    {
        var catalog = await service.GetPlansAsync(request.CancellationToken);
        var response = new SubscriptionPlansResponse(request.CorrelationId())
        {
            Plans = catalog.Plans.ToList(),
            Truncated = catalog.Truncated
        };
        return Results.Ok(response);
    }
}

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans the configured product family offers
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscriptionService service, CancellationToken ct) => await HandleAsync(service, ct))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags(SubscriptionEndpointHelpers.Tag);
    }

    public Task<IResult> HandleAsync(SubscriptionService service, CancellationToken ct) =>
        SubscriptionEndpointHelpers.Run(async () =>
        {
            var response = new ListSubscriptionPlansResponse(System.Guid.NewGuid());
            response.Plans.AddRange(await service.ListPlansAsync(ct));
            return Results.Ok(response);
        });
}

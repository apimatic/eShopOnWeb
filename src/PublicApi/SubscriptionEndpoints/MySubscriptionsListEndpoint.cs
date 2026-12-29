using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the caller's own subscriptions
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, ClaimsPrincipal, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, ILogger<MySubscriptionsListEndpoint> logger, CancellationToken ct) =>
            {
                return await SubscriptionEndpointHelper.RunAsync(logger, async () =>
                    Results.Ok(new ListMySubscriptionsResponse(System.Guid.NewGuid())
                    { Subscriptions = await service.ListMineAsync(user, ct) }));
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, ISubscriptionService service)
    {
        return Results.Ok(new ListMySubscriptionsResponse(System.Guid.NewGuid())
        { Subscriptions = await service.ListMineAsync(user, CancellationToken.None) });
    }
}

using System.Linq;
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

/// <summary>
/// Lists the signed-in shopper's subscriptions
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (System.Security.Claims.ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                var userName = SubscriptionEndpointSupport.UserName(user);
                if (userName is null) return SubscriptionEndpointSupport.Unauthenticated();
                return await HandleAsync(new SubscriptionRequest { UserName = userName }, service, ct);
            })
            .Produces<ListSubscriptionsResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service, CancellationToken ct)
    {
        var items = await service.ListMineAsync(request.UserName, ct);
        return Results.Ok(new ListSubscriptionsResponse(request.CorrelationId()) { Subscriptions = items.ToList() });
    }
}

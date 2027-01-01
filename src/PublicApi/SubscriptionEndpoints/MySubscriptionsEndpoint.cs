using System.Security.Claims;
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
/// Lists the caller's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) => await HandleAsync(user, service, ct))
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, SubscriptionService service, CancellationToken ct)
    {
        var subs = await service.ListMineAsync(CallerIdentity.Username(user), ct);
        return Results.Ok(new MySubscriptionsResponse { Subscriptions = subs });
    }
}

public class MySubscriptionsResponse : BaseResponse
{
    public System.Collections.Generic.IReadOnlyList<SubscriptionDto> Subscriptions { get; set; } = System.Array.Empty<SubscriptionDto>();
}

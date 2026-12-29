using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsResponse
{
    public IReadOnlyList<SubscriptionView> Subscriptions { get; set; } = new List<SubscriptionView>();
}

/// <summary>
/// Lists the caller's subscriptions
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ClaimsPrincipal, ISubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) => await HandleAsync(user, service, ct))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct)
    {
        var name = SubscriptionResults.UserName(user);
        if (name is null) return Results.Unauthorized();
        try
        {
            return Results.Ok(new ListMySubscriptionsResponse { Subscriptions = await service.ListMineAsync(name, ct) });
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionResults.From(ex);
        }
    }
}

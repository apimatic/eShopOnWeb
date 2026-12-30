using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the caller's subscriptions
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, UserManager<ApplicationUser> users, MaxioSubscriptionService service, CancellationToken ct) =>
                await HandleAsync(user, users, service, ct))
            .Produces<ListSubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, UserManager<ApplicationUser> users,
        MaxioSubscriptionService service, CancellationToken ct)
    {
        var shopper = await SubscriptionEndpointSupport.ResolveShopper(user, users);
        if (shopper is null) return Results.Unauthorized();
        try
        {
            var subs = await service.ListMineAsync(shopper, ct);
            var response = new ListSubscriptionsResponse(System.Guid.NewGuid());
            response.Subscriptions.AddRange(subs);
            return Results.Ok(response);
        }
        catch (SubscriptionException ex) { return SubscriptionEndpointSupport.Fail(ex); }
    }
}

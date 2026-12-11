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
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated user's subscriptions (read from Maxio by customer reference).
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal principal, UserManager<ApplicationUser> users, ISubscriptionService service, CancellationToken ct) =>
                await HandleAsync(principal, users, service, ct))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        ISubscriptionService service, CancellationToken ct)
    {
        var user = await SubscriptionEndpointSupport.ResolveUserAsync(principal, users);
        if (user is null) return Results.Unauthorized();

        try
        {
            var (subs, truncated) = await service.ListMineAsync(user.Id, ct);
            return Results.Ok(new ListMySubscriptionsResponse(System.Guid.NewGuid()) { Subscriptions = subs, Truncated = truncated });
        }
        catch (SubscriptionServiceException ex)
        {
            return SubscriptionEndpointSupport.Map(ex);
        }
    }
}

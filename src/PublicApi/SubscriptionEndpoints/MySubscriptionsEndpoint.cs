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
/// Lists the calling user's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal principal, SubscriptionService service, UserManager<ApplicationUser> users, CancellationToken ct)
                => await HandleAsync(principal, service, users, ct))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private static Task<IResult> HandleAsync(ClaimsPrincipal principal, SubscriptionService service, UserManager<ApplicationUser> users, CancellationToken ct) =>
        SubscriptionEndpointSupport.Guard(async () =>
        {
            var user = await SubscriptionEndpointSupport.ResolveAsync(principal, users);
            if (user is null) return Results.Unauthorized();
            var list = await service.GetMySubscriptionsAsync(user, ct);
            return Results.Ok(new ListMySubscriptionsResponse(System.Guid.NewGuid()) { Subscriptions = new(list.Items), Truncated = list.Truncated });
        });
}

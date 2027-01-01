using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the caller's own subscriptions (identity comes from the JWT).
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, (string UserName, CancellationToken Ct), ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
                await HandleAsync((Caller.Name(user), ct), service))
            .Produces<MySubscriptions>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync((string UserName, CancellationToken Ct) request, ISubscriptionService service)
        => Results.Ok(await service.ListMineAsync(request.UserName, request.Ct));
}

internal static class Caller
{
    public static string Name(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new SubscriptionException(401, "The token carries no user name.");
}

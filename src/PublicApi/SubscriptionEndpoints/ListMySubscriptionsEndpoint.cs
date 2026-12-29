using System.Security.Claims;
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
/// Lists the caller's subscriptions
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CallerResolver resolver, ClaimsPrincipal user, CancellationToken ct) =>
            {
                return await HandleAsync(service, resolver, user, ct);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService service, CallerResolver resolver, ClaimsPrincipal user, CancellationToken ct) =>
        EndpointResults.Run(async () =>
        {
            var caller = await resolver.ResolveAsync(user);
            var subs = await service.ListMySubscriptionsAsync(caller, ct);
            return Results.Ok(new ListMySubscriptionsResponse { Subscriptions = new(subs) });
        });
}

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
/// Cancels one of the caller's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ISubscriptionService service, CallerResolver resolver, ClaimsPrincipal user, CancellationToken ct) =>
            {
                return await HandleAsync(new CancelMySubscriptionRequest(subscriptionId), service, resolver, user, ct);
            })
            .Produces<SubscriptionDetailsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CancelMySubscriptionRequest request, ISubscriptionService service, CallerResolver resolver, ClaimsPrincipal user, CancellationToken ct) =>
        EndpointResults.Run(async () =>
        {
            var caller = await resolver.ResolveAsync(user);
            var sub = await service.CancelAsync(caller, request.SubscriptionId, ct);
            return Results.Ok(new SubscriptionDetailsResponse(request.CorrelationId()) { Subscription = sub });
        });
}

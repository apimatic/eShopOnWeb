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
/// Subscribes the caller to a plan (idempotent per caller and plan)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleBody? body, ISubscriptionService service, CallerResolver resolver, ClaimsPrincipal user, CancellationToken ct) =>
            {
                return await HandleAsync(new SubscribeRequest(body?.Resolve()), service, resolver, user, ct);
            })
            .Produces<SubscriptionDetailsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service, CallerResolver resolver, ClaimsPrincipal user, CancellationToken ct) =>
        EndpointResults.Run(async () =>
        {
            var caller = await resolver.ResolveAsync(user);
            var sub = await service.SubscribeAsync(caller, request.PlanHandle ?? "", ct);
            return Results.Ok(new SubscriptionDetailsResponse(request.CorrelationId()) { Subscription = sub });
        });
}

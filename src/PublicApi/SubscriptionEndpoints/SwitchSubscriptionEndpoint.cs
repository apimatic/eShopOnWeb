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
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanHandleBody? body, ISubscriptionService service, CallerResolver resolver, ClaimsPrincipal user, CancellationToken ct) =>
            {
                return await HandleAsync(new SwitchSubscriptionRequest(subscriptionId, body?.Resolve()), service, resolver, user, ct);
            })
            .Produces<SubscriptionDetailsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SwitchSubscriptionRequest request, ISubscriptionService service, CallerResolver resolver, ClaimsPrincipal user, CancellationToken ct) =>
        EndpointResults.Run(async () =>
        {
            var caller = await resolver.ResolveAsync(user);
            var sub = await service.SwitchPlanAsync(caller, request.SubscriptionId, request.PlanHandle ?? "", ct);
            return Results.Ok(new SubscriptionDetailsResponse(request.CorrelationId()) { Subscription = sub });
        });
}

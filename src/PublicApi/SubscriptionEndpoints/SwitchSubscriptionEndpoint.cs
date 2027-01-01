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
/// Moves one of the caller's subscriptions to another plan.
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, (string UserName, int SubscriptionId, SwitchSubscriptionRequest Body, CancellationToken Ct), ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SwitchSubscriptionRequest? body, ISubscriptionService service, CancellationToken ct) =>
                await HandleAsync((Caller.Name(user), subscriptionId, body ?? new SwitchSubscriptionRequest(), ct), service))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync((string UserName, int SubscriptionId, SwitchSubscriptionRequest Body, CancellationToken Ct) request, ISubscriptionService service)
    {
        var handle = request.Body.Resolved;
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(400, "A new plan handle is required (planHandle).");
        return Results.Ok(await service.SwitchAsync(request.UserName, request.SubscriptionId, handle, request.Ct));
    }
}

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
/// Subscribes the caller to a plan (idempotent per caller and plan).
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, (string UserName, SubscribeRequest Body, CancellationToken Ct), ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SubscribeRequest? body, ISubscriptionService service, CancellationToken ct) =>
                await HandleAsync((Caller.Name(user), body ?? new SubscribeRequest(), ct), service))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync((string UserName, SubscribeRequest Body, CancellationToken Ct) request, ISubscriptionService service)
        => Results.Ok(await service.SubscribeAsync(request.UserName, request.Body.Resolved, request.Ct));
}

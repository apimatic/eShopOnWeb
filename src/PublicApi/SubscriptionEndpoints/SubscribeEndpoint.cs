using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the calling user to a plan
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscriptionRequest, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeBody body, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                await HandleAsync(new SubscriptionRequest { UserName = user.Identity?.Name, PlanHandle = body.PlanHandle, Cancellation = ct }, service))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, SubscriptionService service) =>
        SubscriptionResults.Run(request, async () => Results.Ok(await service.SubscribeAsync(request.UserName, request.PlanHandle, request.Cancellation)));
}

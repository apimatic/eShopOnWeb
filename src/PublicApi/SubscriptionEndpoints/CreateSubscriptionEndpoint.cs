using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the signed-in shopper to a plan (idempotent: repeating it returns the existing subscription)
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeBody? body, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                return await HandleAsync(new SubscribeRequest
                {
                    PlanHandle = body?.PlanHandle,
                    UserName = user.Identity?.Name ?? "",
                    Cancellation = ct
                }, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service)
    {
        var subscription = await service.SubscribeAsync(request.UserName, request.PlanHandle, request.Cancellation);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId(), subscription));
    }
}

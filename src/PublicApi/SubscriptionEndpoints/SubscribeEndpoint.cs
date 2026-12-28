using System.Threading;
using System.Threading.Tasks;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribes the authenticated user to a plan</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (ClaimsPrincipal user, SubscribeRequestBody body, ISubscriptionService service, CancellationToken ct) =>
                SubscriptionHttp.Run(async () =>
                {
                    var (sub, created) = await service.SubscribeAsync(SubscriptionHttp.UserName(user), body?.PlanHandle, ct);
                    return created
                        ? Results.Created($"api/my-subscriptions", sub)
                        : Results.Ok(sub);
                }))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .Produces<SubscriptionDto>()
            .Produces<ErrorBody>(StatusCodes.Status400BadRequest)
            .Produces<ErrorBody>(StatusCodes.Status422UnprocessableEntity)
            .WithTags("SubscriptionEndpoints");
    }
}

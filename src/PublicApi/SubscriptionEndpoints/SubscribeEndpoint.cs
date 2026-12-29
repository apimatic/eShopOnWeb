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

/// <summary>Subscribes the signed-in shopper to a plan (idempotent per user and plan).</summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeEndpoint.Request, ISubscriptionService>
{
    public record Request(string? UserName, string? PlanHandle);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeBody body, ClaimsPrincipal user, ISubscriptionService service) =>
            {
                return await HandleAsync(new Request(SubscriptionEndpointSupport.UserName(user), body?.PlanHandle), service);
            })
            .Produces<SubscriptionDto>()
            .WithTags(SubscriptionEndpointSupport.TAG);
    }

    public Task<IResult> HandleAsync(Request request, ISubscriptionService service) =>
        SubscriptionEndpointSupport.RunAsync(async () =>
            request.UserName is null
                ? Results.Unauthorized()
                : Results.Ok(await service.SubscribeAsync(request.UserName, request.PlanHandle)));
}

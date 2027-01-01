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

/// <summary>Subscribes the caller to a plan (idempotent per user and plan)</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, SubscribeRequest request, ISubscriptionService service, CancellationToken ct) =>
                await SubscriptionEndpointSupport.Run(user, id => HandleAsync(id, request, service, ct)))
            .Produces<SubscriptionDto>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(string userId, SubscribeRequest request, ISubscriptionService service, CancellationToken ct) =>
        Results.Ok(await service.SubscribeAsync(userId, request.PlanHandle, ct));
}

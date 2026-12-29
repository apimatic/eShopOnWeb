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
/// Subscribes the caller to a plan
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscriptionCall, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleBody? body, ClaimsPrincipal user, CancellationToken ct, ISubscriptionService service) =>
                await HandleAsync(new SubscriptionCall { UserName = user.Identity?.Name, PlanHandle = body?.PlanHandle, Ct = ct }, service))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionCall request, ISubscriptionService service) =>
        SubscriptionResults.Run(() => service.SubscribeAsync(request.UserName, request.PlanHandle, request.Ct));
}

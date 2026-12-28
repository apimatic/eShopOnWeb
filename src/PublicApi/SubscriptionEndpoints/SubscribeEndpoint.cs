using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the calling shopper to a plan (idempotent: repeats answer with the subscription already held)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService service, UserManager<ApplicationUser> users, CancellationToken ct) =>
            {
                return await HandleAsync(request, user, service, users, ct);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService service, UserManager<ApplicationUser> users) =>
        HandleAsync(request, user, service, users, CancellationToken.None);

    public Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService service, UserManager<ApplicationUser> users, CancellationToken ct) =>
        SubscriptionEndpointSupport.RunAsync(async () =>
        {
            var who = await SubscriptionEndpointSupport.ResolveAsync(user, users);
            if (who is null) return Results.Unauthorized();
            var view = await service.SubscribeAsync(who, request.PlanHandle ?? string.Empty, ct);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId(), view));
        });
}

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
/// Moves one of the calling shopper's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService service, UserManager<ApplicationUser> users, CancellationToken ct) =>
            {
                return await HandleAsync(subscriptionId, request, user, service, users, ct);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService service, UserManager<ApplicationUser> users) =>
        HandleAsync(subscriptionId, request, user, service, users, CancellationToken.None);

    public Task<IResult> HandleAsync(int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService service, UserManager<ApplicationUser> users, CancellationToken ct) =>
        SubscriptionEndpointSupport.RunAsync(async () =>
        {
            var who = await SubscriptionEndpointSupport.ResolveAsync(user, users);
            if (who is null) return Results.Unauthorized();
            var view = await service.SwitchAsync(who, subscriptionId, request.PlanHandle ?? string.Empty, ct);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId(), view));
        });
}

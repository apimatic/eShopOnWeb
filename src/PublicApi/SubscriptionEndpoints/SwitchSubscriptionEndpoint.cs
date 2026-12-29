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
/// Moves one of the shopper's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct)
                => await HandleAsync(subscriptionId, request, user, service, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
        SubscriptionEndpointSupport.Execute(async () =>
        {
            var reference = SubscriptionEndpointSupport.CallerReference(user);
            if (reference is null)
            {
                return SubscriptionEndpointSupport.Unauthorized();
            }
            if (string.IsNullOrWhiteSpace(request?.PlanHandle))
            {
                return Results.BadRequest(new { statusCode = 400, message = "planHandle is required." });
            }
            var subscription = await service.SwitchPlanAsync(reference, subscriptionId, request.PlanHandle, ct);
            return Results.Ok(new SubscriptionResponse(System.Guid.NewGuid()) { Subscription = subscription });
        });
}

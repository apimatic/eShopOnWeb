using System.Security.Claims;
using System.Threading;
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
/// Subscribes the calling user to a plan (idempotent: a repeat returns the existing subscription)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> userManager,
                ISubscriptionService service, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request?.PlanHandle))
                    return Results.Problem(detail: "planHandle is required.", statusCode: StatusCodes.Status400BadRequest);

                return await SubscriptionEndpointSupport.ExecuteAsync(principal, userManager, async user =>
                {
                    var (sub, created) = await service.SubscribeAsync(user, request.PlanHandle.Trim(), ct);
                    var response = new SubscriptionResponse(request.CorrelationId())
                    {
                        Subscription = SubscriptionItem.From(sub)
                    };
                    return created
                        ? Results.Created($"api/my-subscriptions", response)
                        : Results.Ok(response);
                });
            })
            .Produces<SubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. Safe to call twice: a second call never creates a second subscription.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService subscriptions, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, user, subscriptions, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ClaimsPrincipal user,
        ISubscriptionService subscriptions, CancellationToken cancellationToken)
    {
        var userKey = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userKey))
            return Results.Unauthorized();

        var planHandle = string.IsNullOrWhiteSpace(request.PlanHandle) ? subscriptions.DefaultPlanHandle : request.PlanHandle.Trim();
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionException(400, "planHandle is required. Use GET /api/subscription-plans.");

        var info = await subscriptions.SubscribeAsync(userKey, planHandle, cancellationToken);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = SubscriptionMapping.ToDto(info)
        };
        return Results.Created("api/my-subscriptions", response);
    }
}

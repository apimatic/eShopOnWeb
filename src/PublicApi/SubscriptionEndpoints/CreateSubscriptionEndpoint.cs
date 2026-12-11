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

/// <summary>
/// Subscribes the authenticated user to a plan (idempotent: a double-submit never creates a second customer or subscription)
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, MaxioSubscriptionService service, ClaimsPrincipal user, CancellationToken requestAborted) =>
            {
                return await HandleAsync(request, service, user, requestAborted);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, MaxioSubscriptionService service, ClaimsPrincipal user, CancellationToken requestAborted)
    {
        // Identity comes from the token only; nothing about the caller is taken from the body.
        var userName = user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(userName))
            return Results.Unauthorized();

        using var budget = service.CreateBudget(requestAborted);
        var subscription = await service.SubscribeAsync(userName, request.PlanHandle, budget.Token);
        var response = new SubscribeResponse(request.CorrelationId()) { Subscription = subscription };
        return Results.Created("api/my-subscriptions", response);
    }
}

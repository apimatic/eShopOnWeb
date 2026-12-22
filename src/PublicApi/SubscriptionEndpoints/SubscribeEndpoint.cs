using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan, with Maxio (Advanced Billing) as the billing
/// system of record. A Maxio customer is ensured for the user first (idempotently), then the
/// plan subscription is created.
///
/// The operation is idempotent: if the user already has a current subscription for the plan,
/// that subscription is returned (200 OK) instead of creating a duplicate (201 Created).
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, IMaxioSubscriptionService subscriptionService, ClaimsPrincipal user) =>
            {
                var callerEmail = user.Identity?.Name;
                if (string.IsNullOrWhiteSpace(callerEmail))
                {
                    return Results.Unauthorized();
                }

                // The caller's identity always comes from the verified JWT, never from the body.
                request.CallerEmail = callerEmail;

                return await HandleAsync(request, subscriptionService);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, IMaxioSubscriptionService subscriptionService)
    {
        var result = await subscriptionService.SubscribeAsync(request.CallerEmail!, request.PlanHandle);

        var response = new SubscribeResponse(request.CorrelationId())
        {
            Subscription = SubscriptionDto.FromMaxio(result.Subscription),
        };

        // 201 when the subscription was created, 200 when an existing current one was returned.
        return result.IsNew
            ? Results.Created($"api/subscriptions/{result.Subscription.Id}", response)
            : Results.Ok(response);
    }
}
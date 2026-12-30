using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the caller to a plan. Idempotent: if the caller already holds a live subscription to the plan,
/// that subscription is returned (200) instead of creating another one (201).
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanSelectionRequestBody body, ClaimsPrincipal user, ShopperIdentityResolver shoppers,
                ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var caller = await shoppers.ResolveAsync(user);
                if (caller is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new CreateSubscriptionRequest(caller, body.PlanHandle, cancellationToken), billing);
            })
            .Produces<SubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionResponse>()
            .Produces<BillingErrorDetails>(StatusCodes.Status400BadRequest)
            .Produces<BillingErrorDetails>(StatusCodes.Status422UnprocessableEntity)
            .Produces<BillingErrorDetails>(StatusCodes.Status504GatewayTimeout)
            .WithTags(SubscriptionEndpointTags.Tag);
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionBillingService billing)
    {
        var response = new SubscriptionResponse(request.CorrelationId());

        var result = await billing.SubscribeAsync(request.Caller, request.PlanHandle ?? string.Empty, request.CancellationToken);
        response.Subscription = result.Subscription;
        response.Created = result.Created;

        return result.Created
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }
}

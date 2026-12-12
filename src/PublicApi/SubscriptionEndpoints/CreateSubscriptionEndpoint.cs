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
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the calling shopper to a plan. Idempotent per (shopper, plan): repeating the request —
/// double-click, retry, second tab — returns the same subscription (201 when this call created it,
/// 200 when it already existed). Never 409.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionCommand, ISubscriptionBillingService>
{
    private const int MaxPlanHandleLength = 255;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> userManager,
             ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var user = await SubscriptionEndpointSupport.ResolveUserAsync(principal, userManager);
                if (user is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new CreateSubscriptionCommand(request, user, cancellationToken), billing);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<BillingErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<BillingErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .Produces<BillingErrorResponse>(StatusCodes.Status502BadGateway)
            .Produces<BillingErrorResponse>(StatusCodes.Status503ServiceUnavailable)
            .Produces<BillingErrorResponse>(StatusCodes.Status504GatewayTimeout)
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionCommand command, ISubscriptionBillingService billing)
    {
        var request = command.Request;
        var planHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(planHandle) || planHandle.Length > MaxPlanHandleLength)
        {
            return SubscriptionEndpointSupport.Error(request.CorrelationId(), StatusCodes.Status400BadRequest,
                "planHandle is required: pick one of the handles returned by GET /api/subscription-plans.");
        }

        try
        {
            var result = await billing.SubscribeAsync(command.User, planHandle, command.CancellationToken);
            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = result.Subscription,
                Created = result.Created,
            };

            return result.Created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (BillingException ex)
        {
            return SubscriptionEndpointSupport.Error(request.CorrelationId(), ex);
        }
    }
}

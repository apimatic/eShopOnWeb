using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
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
/// Subscribes the calling user to a plan. Idempotent per (user, plan): a repeated or concurrent request
/// returns the existing subscription instead of creating another one.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> userManager,
                SubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, principal, userManager, subscriptionService, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status202Accepted)
            .Produces<ErrorDetails>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces<ErrorDetails>(StatusCodes.Status409Conflict)
            .Produces<ErrorDetails>(StatusCodes.Status422UnprocessableEntity)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager, SubscriptionService subscriptionService, CancellationToken cancellationToken)
    {
        var planHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(planHandle))
        {
            return Results.BadRequest(new ErrorDetails { StatusCode = StatusCodes.Status400BadRequest, Message = "planHandle is required." });
        }

        var user = await BillingUserResolver.ResolveAsync(principal, userManager);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var result = await subscriptionService.SubscribeAsync(user, planHandle, cancellationToken);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            PlanHandle = result.PlanHandle,
            // An adopted subscription keeps the reference it was created with at Maxio.
            SubscriptionReference = result.Subscription?.Reference ?? result.SubscriptionReference,
            Subscription = result.Subscription?.ToDto(),
        };

        switch (result.Outcome)
        {
            case SubscribeOutcome.Created:
                response.Status = "created";
                response.Message = "Subscription created.";
                return Results.Created("api/my-subscriptions", response);
            case SubscribeOutcome.AlreadySubscribed:
                response.Status = "already_subscribed";
                response.Message = "You already have a subscription to this plan.";
                return Results.Ok(response);
            default:
                response.Status = "pending_confirmation";
                response.Message = "The billing provider has not confirmed the subscription yet. Check GET /api/my-subscriptions shortly; do not resubmit.";
                return Results.Accepted("api/my-subscriptions", response);
        }
    }
}

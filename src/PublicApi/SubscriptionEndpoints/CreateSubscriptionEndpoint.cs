using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the caller to a plan. Ensures a Maxio customer exists for the caller first. Idempotent: if the caller
/// already holds a live subscription to the plan, that subscription is returned (200) and nothing new is created.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscriptionCommand, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, SubscriberResolver subscribers,
                ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var caller = await subscribers.ResolveAsync(user);
                if (caller is null)
                    return Results.Unauthorized();

                var planHandle = request.PlanHandle ?? request.ProductHandle;
                return await HandleAsync(new SubscriptionCommand(caller, cancellationToken, planHandle: planHandle?.Trim()), billing);
            })
            .Produces<SubscriptionWriteResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionWriteResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionCommand request, ISubscriptionBillingService billing)
    {
        var result = await billing.SubscribeAsync(request.Caller, request.PlanHandle, request.CancellationToken);
        var response = SubscriptionWriteResponse.From(request.CorrelationId(), result);

        return result.Outcome == BillingWriteOutcome.AlreadyInEffect
            ? Results.Ok(response)
            : Results.Created("api/my-subscriptions", response);
    }
}

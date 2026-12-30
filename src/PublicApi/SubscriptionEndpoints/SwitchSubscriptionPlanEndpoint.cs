using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the calling shopper's subscriptions to another plan. Repeating the request once the
/// subscription is on the new plan returns it unchanged (<c>changed: false</c>).
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, SubscriptionBillingService>
{
    private readonly ILogger<SwitchSubscriptionPlanEndpoint> _logger;

    public SwitchSubscriptionPlanEndpoint(ILogger<SwitchSubscriptionPlanEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, ClaimsPrincipal user,
                SubscriptionBillingService billing, CancellationToken requestAborted) =>
            {
                request.SubscriptionId = subscriptionId;
                request.Caller = SubscriptionCaller.From(user, requestAborted);
                return await HandleAsync(request, billing);
            })
            .Produces<SwitchSubscriptionPlanResponse>()
            .Produces<BillingErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<BillingErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<BillingErrorResponse>(StatusCodes.Status409Conflict)
            .Produces<BillingErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .Produces<BillingErrorResponse>(StatusCodes.Status504GatewayTimeout)
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, SubscriptionBillingService billing) =>
        SubscriptionEndpointSupport.RunAsync(request, _logger, async caller =>
        {
            if (string.IsNullOrWhiteSpace(request.PlanHandle))
            {
                return SubscriptionEndpointSupport.Error(StatusCodes.Status400BadRequest,
                    "planHandle is required (see GET /api/subscription-plans).", request.CorrelationId());
            }

            var outcome = await billing.SwitchPlanAsync(caller.UserName, request.SubscriptionId, request.PlanHandle,
                caller.RequestAborted);

            return Results.Ok(new SwitchSubscriptionPlanResponse(request.CorrelationId())
            {
                Subscription = outcome.Subscription,
                Changed = outcome.Changed,
            });
        });
}

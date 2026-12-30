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
/// Moves one of the calling shopper's subscriptions to another plan, effective immediately.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, Subscriber, CancellationToken>
{
    private readonly ISubscriptionBillingService _billing;

    public SwitchSubscriptionPlanEndpoint(ISubscriptionBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest? request, ClaimsPrincipal user, ISubscriberResolver subscribers, CancellationToken cancellationToken) =>
            {
                var subscriber = await subscribers.ResolveAsync(user);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }

                request ??= new SwitchSubscriptionPlanRequest();
                request.SubscriptionId = subscriptionId;
                return await HandleAsync(request, subscriber, cancellationToken);
            })
            .Accepts<SwitchSubscriptionPlanRequest>("application/json")
            .Produces<SubscriptionChangedResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, Subscriber subscriber, CancellationToken cancellationToken)
    {
        var response = new SubscriptionChangedResponse(request.CorrelationId());

        var subscription = await _billing.SwitchPlanAsync(subscriber, request.SubscriptionId, request.PlanHandle ?? string.Empty, cancellationToken);
        response.Subscription = SubscriptionDto.From(subscription);

        return Results.Ok(response);
    }
}

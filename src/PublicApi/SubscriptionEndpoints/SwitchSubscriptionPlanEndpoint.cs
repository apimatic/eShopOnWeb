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
/// Moves one of the calling shopper's subscriptions to another plan, effective immediately
/// (the new price applies from the next billing period). Repeating it is harmless.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, ClaimsPrincipal user, ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var userName = SubscriberIdentity.UserName(user);
                if (userName is null)
                    return Results.Unauthorized();

                request.SubscriptionId = subscriptionId;
                request.UserName = userName;
                request.CancellationToken = cancellationToken;
                return await HandleAsync(request, billing);
            })
            .Produces<SubscriptionChangeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, ISubscriptionBillingService billing)
    {
        var response = new SubscriptionChangeResponse(request.CorrelationId());

        var subscription = await billing.SwitchPlanAsync(request.UserName, request.SubscriptionId, request.PlanHandle ?? string.Empty, request.CancellationToken);
        response.Subscription = SubscriptionDto.From(subscription);

        return Results.Ok(response);
    }
}

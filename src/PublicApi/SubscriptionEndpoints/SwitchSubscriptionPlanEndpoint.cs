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
/// Moves one of the caller's subscriptions to another plan, effective immediately. Repeating the request once the
/// subscription is on that plan returns it unchanged.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SubscriptionCommand, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, ClaimsPrincipal user, SubscriberResolver subscribers,
                ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var caller = await subscribers.ResolveAsync(user);
                if (caller is null)
                    return Results.Unauthorized();

                var planHandle = request.PlanHandle ?? request.ProductHandle;
                return await HandleAsync(new SubscriptionCommand(caller, cancellationToken, subscriptionId, planHandle?.Trim()), billing);
            })
            .Produces<SubscriptionWriteResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionCommand request, ISubscriptionBillingService billing)
    {
        var result = await billing.SwitchPlanAsync(request.Caller, request.SubscriptionId, request.PlanHandle, request.CancellationToken);
        return Results.Ok(SubscriptionWriteResponse.From(request.CorrelationId(), result));
    }
}

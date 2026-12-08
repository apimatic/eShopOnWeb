using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Switches one of the signed-in shopper's subscriptions to another plan
/// </summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ClaimsPrincipal user, int subscriptionId, SwitchPlanRequest request, BillingService billing, CancellationToken ct) =>
            {
                var dto = await billing.Switch(BuyerId.From(user), subscriptionId, request.PlanHandle, ct);
                return Results.Ok(new SubscriptionDetailResponse(request.CorrelationId()) { Subscription = dto });
            })
            .Produces<SubscriptionDetailResponse>()
            .WithTags("BillingEndpoints");
    }
}

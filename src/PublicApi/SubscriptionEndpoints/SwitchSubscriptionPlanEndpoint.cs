using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the shopper's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, [FromBody] SwitchPlanRequest request, ClaimsPrincipal user, ISubscriptionBilling billing, CancellationToken ct)
                => await HandleAsync(subscriptionId, request, user, billing, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, ISubscriptionBilling billing, CancellationToken ct)
    {
        var userKey = SubscriptionEndpointSupport.UserKey(user);
        if (userKey is null) return Results.Unauthorized();

        var response = new SubscriptionResponse(request.CorrelationId());
        try
        {
            response.Subscription = await billing.SwitchPlanAsync(userKey, subscriptionId, request.PlanHandle, ct);
            return Results.Ok(response);
        }
        catch (BillingException ex)
        {
            return SubscriptionEndpointSupport.Failure(ex, response.CorrelationId());
        }
    }
}

using System.Security.Claims;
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
/// Moves one of the shopper's subscriptions to another plan, effective immediately
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, ClaimsPrincipal user, ISubscriptionBillingService billing) =>
            {
                if (!request.TryBindShopper(user)) return Results.Unauthorized();
                request.SubscriptionId = subscriptionId;
                return await HandleAsync(request, billing);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, ISubscriptionBillingService billing)
    {
        var response = new SubscriptionResponse(request.CorrelationId());

        var subscription = await billing.SwitchPlanAsync(request.UserName, request.SubscriptionId, request.PlanHandle);
        response.Subscription = SubscriptionDto.From(subscription);

        return Results.Ok(response);
    }
}

public class SwitchSubscriptionPlanRequest : ShopperRequest
{
    [System.Text.Json.Serialization.JsonIgnore]
    public int SubscriptionId { get; set; }

    /// <summary>Handle of the plan to move to (one returned by GET api/subscription-plans).</summary>
    public string PlanHandle { get; set; } = string.Empty;
}

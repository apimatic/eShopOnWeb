using System.Security.Claims;
using System.Text.Json.Serialization;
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
/// Moves one of the calling shopper's subscriptions to another plan.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, ClaimsPrincipal user, BillingCallerResolver callers, ISubscriptionBillingService billing) =>
            {
                request.SubscriptionId = subscriptionId;
                request.Caller = await callers.ResolveAsync(user);
                return await HandleAsync(request, billing);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, ISubscriptionBillingService billing)
    {
        var response = new SubscriptionResponse(request.CorrelationId());

        var outcome = await billing.SwitchPlanAsync(request.Caller!, request.SubscriptionId, request.PlanHandle ?? string.Empty);
        response.Subscription = outcome.Subscription;
        response.Changed = outcome.Changed;

        return Results.Ok(response);
    }
}

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    /// <summary>Handle of the new plan, as listed by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }

    [JsonIgnore]
    public int SubscriptionId { get; set; }

    [JsonIgnore]
    public BillingCustomer? Caller { get; set; }
}

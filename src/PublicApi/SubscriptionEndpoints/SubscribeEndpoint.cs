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
/// Subscribes the calling shopper to a plan. Repeatable: a double-click returns the subscription already held
/// (200) instead of creating a second one (201).
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, BillingCallerResolver callers, ISubscriptionBillingService billing) =>
            {
                request.Caller = await callers.ResolveAsync(user);
                return await HandleAsync(request, billing);
            })
            .Produces<SubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionBillingService billing)
    {
        var response = new SubscriptionResponse(request.CorrelationId());

        var outcome = await billing.SubscribeAsync(request.Caller!, request.PlanHandle ?? string.Empty);
        response.Subscription = outcome.Subscription;
        response.Changed = outcome.Created;

        return outcome.Created
            ? Results.Created($"api/my-subscriptions#{outcome.Subscription.Id}", response)
            : Results.Ok(response);
    }
}

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to, as listed by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Set from the bearer token; never read from the request body.</summary>
    [JsonIgnore]
    public BillingCustomer? Caller { get; set; }
}

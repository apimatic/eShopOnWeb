using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (must be offered by the configured product family).</summary>
    public string? PlanHandle { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(System.Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }

    public SubscriptionDto Subscription { get; set; } = new();
}

/// <summary>
/// Subscribes the caller to a plan (idempotent: a repeat returns the existing live subscription)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, IMaxioSubscriptionService service, CancellationToken ct) =>
            {
                var result = await service.SubscribeAsync(user, request.PlanHandle ?? string.Empty, ct);
                var response = new SubscriptionResponse(request.CorrelationId()) { Subscription = result.Subscription };
                return result.Created
                    ? Results.Created($"api/my-subscriptions", response)
                    : Results.Ok(response);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

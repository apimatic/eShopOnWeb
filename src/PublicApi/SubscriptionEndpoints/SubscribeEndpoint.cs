using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (one of GET /api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Subscribes the signed-in shopper to a plan
/// </summary>
[Authorize(AuthenticationSchemes = SubscriptionEndpointHelper.AUTH_SCHEME)]
public class SubscribeEndpoint : EndpointBaseAsync
    .WithRequest<SubscribeRequest>
    .WithActionResult<SubscriptionResponse>
{
    private readonly ISubscriptionService _service;

    public SubscribeEndpoint(ISubscriptionService service) => _service = service;

    [HttpPost("api/subscriptions")]
    [SwaggerOperation(
        Summary = "Subscribes to a plan",
        Description = "Subscribes the caller (identity from the JWT) to a plan; repeated requests return the existing live subscription",
        OperationId = "subscriptions.subscribe",
        Tags = new[] { "SubscriptionEndpoints" })
    ]
    public override Task<ActionResult<SubscriptionResponse>> HandleAsync(
        [FromBody] SubscribeRequest request, CancellationToken cancellationToken = default) =>
        SubscriptionEndpointHelper.Run(this, async userName =>
            new SubscriptionResponse(request.CorrelationId(),
                await _service.SubscribeAsync(userName, request.PlanHandle, cancellationToken)));
}

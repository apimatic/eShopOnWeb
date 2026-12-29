using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    [FromRoute] public int SubscriptionId { get; set; }

    /// <summary>Handle of the plan to move to.</summary>
    [FromBody] public SwitchPlanBody Body { get; set; } = new();
}

public class SwitchPlanBody
{
    public string PlanHandle { get; set; } = string.Empty;
}

/// <summary>
/// Moves one of the caller's subscriptions to another plan
/// </summary>
[Authorize(AuthenticationSchemes = SubscriptionEndpointHelper.AUTH_SCHEME)]
public class SwitchSubscriptionPlanEndpoint : EndpointBaseAsync
    .WithRequest<SwitchSubscriptionPlanRequest>
    .WithActionResult<SubscriptionResponse>
{
    private readonly ISubscriptionService _service;

    public SwitchSubscriptionPlanEndpoint(ISubscriptionService service) => _service = service;

    [HttpPost("api/subscriptions/{subscriptionId}/switch")]
    [SwaggerOperation(
        Summary = "Switches the plan of a subscription",
        Description = "Moves the caller's subscription to another offered plan",
        OperationId = "subscriptions.switch",
        Tags = new[] { "SubscriptionEndpoints" })
    ]
    public override Task<ActionResult<SubscriptionResponse>> HandleAsync(
        [FromRoute] SwitchSubscriptionPlanRequest request, CancellationToken cancellationToken = default) =>
        SubscriptionEndpointHelper.Run(this, async userName =>
            new SubscriptionResponse(request.CorrelationId(),
                await _service.SwitchPlanAsync(userName, request.SubscriptionId, request.Body?.PlanHandle ?? string.Empty, cancellationToken)));
}

using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CancelSubscriptionRequest : BaseRequest
{
    [FromRoute] public int SubscriptionId { get; set; }
}

/// <summary>
/// Cancels one of the caller's subscriptions
/// </summary>
[Authorize(AuthenticationSchemes = SubscriptionEndpointHelper.AUTH_SCHEME)]
public class CancelSubscriptionEndpoint : EndpointBaseAsync
    .WithRequest<CancelSubscriptionRequest>
    .WithActionResult<SubscriptionResponse>
{
    private readonly ISubscriptionService _service;

    public CancelSubscriptionEndpoint(ISubscriptionService service) => _service = service;

    [HttpPost("api/subscriptions/{subscriptionId}/cancel")]
    [SwaggerOperation(
        Summary = "Cancels a subscription",
        Description = "Cancels the caller's subscription; a repeat on an already canceled subscription returns it as is",
        OperationId = "subscriptions.cancel",
        Tags = new[] { "SubscriptionEndpoints" })
    ]
    public override Task<ActionResult<SubscriptionResponse>> HandleAsync(
        [FromRoute] CancelSubscriptionRequest request, CancellationToken cancellationToken = default) =>
        SubscriptionEndpointHelper.Run(this, async userName =>
            new SubscriptionResponse(request.CorrelationId(),
                await _service.CancelAsync(userName, request.SubscriptionId, cancellationToken)));
}

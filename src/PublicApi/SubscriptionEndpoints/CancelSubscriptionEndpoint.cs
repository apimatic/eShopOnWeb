using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CancelSubscriptionRequest : BaseRequest
{
    [FromRoute] public int SubscriptionId { get; set; }
}

/// <summary>Cancels one of the caller's subscriptions immediately.</summary>
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class CancelSubscriptionEndpoint : EndpointBaseAsync.WithRequest<CancelSubscriptionRequest>.WithActionResult<SubscriptionResponse>
{
    private readonly ISubscriptionService _service;
    public CancelSubscriptionEndpoint(ISubscriptionService service) => _service = service;

    [HttpPost("api/subscriptions/{subscriptionId}/cancel")]
    [SwaggerOperation(Summary = "Cancels a subscription", OperationId = "subscriptions.cancel", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscriptionResponse>> HandleAsync([FromRoute] CancelSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        var response = new SubscriptionResponse(request.CorrelationId());
        response.Subscription = await _service.CancelAsync(CallerIdentity.From(User), request.SubscriptionId, cancellationToken);
        return response;
    }
}

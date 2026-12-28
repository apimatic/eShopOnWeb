using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchPlanBody
{
    public string PlanHandle { get; set; } = string.Empty;
}

public class SwitchSubscriptionRequest : BaseRequest
{
    [FromRoute] public int SubscriptionId { get; set; }
    [FromBody] public SwitchPlanBody Body { get; set; } = new();
}

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SwitchSubscriptionEndpoint : EndpointBaseAsync.WithRequest<SwitchSubscriptionRequest>.WithActionResult<SubscriptionResponse>
{
    private readonly ISubscriptionService _service;
    public SwitchSubscriptionEndpoint(ISubscriptionService service) => _service = service;

    [HttpPost("api/subscriptions/{subscriptionId}/switch")]
    [SwaggerOperation(Summary = "Switches a subscription to another plan", OperationId = "subscriptions.switch", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscriptionResponse>> HandleAsync([FromRoute] SwitchSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        var response = new SubscriptionResponse(request.CorrelationId());
        response.Subscription = await _service.SwitchAsync(CallerIdentity.From(User), request.SubscriptionId, request.Body.PlanHandle, cancellationToken);
        return response;
    }
}

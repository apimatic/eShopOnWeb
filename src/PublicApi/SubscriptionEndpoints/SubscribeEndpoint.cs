using System;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to; defaults to the Pro plan.</summary>
    public string? PlanHandle { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionDto Subscription { get; set; } = new();
}

/// <summary>Subscribes the caller to a plan (idempotent).</summary>
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscribeEndpoint : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscriptionResponse>
{
    private readonly ISubscriptionService _service;
    public SubscribeEndpoint(ISubscriptionService service) => _service = service;

    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribes the caller to a plan", OperationId = "subscriptions.subscribe", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscriptionResponse>> HandleAsync([FromBody] SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        var response = new SubscriptionResponse(request.CorrelationId());
        response.Subscription = await _service.SubscribeAsync(CallerIdentity.From(User), request.PlanHandle, cancellationToken);
        return response;
    }
}

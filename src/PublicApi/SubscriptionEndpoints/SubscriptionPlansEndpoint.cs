using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansRequest : BaseRequest { }

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public IReadOnlyList<PlanDto> Plans { get; set; } = Array.Empty<PlanDto>();
    /// <summary>True when the plan list was cut short by a safety cap.</summary>
    public bool Truncated { get; set; }
}

/// <summary>
/// Lists the subscription plans on offer
/// </summary>
[Authorize(AuthenticationSchemes = SubscriptionEndpointHelper.AUTH_SCHEME)]
public class SubscriptionPlansEndpoint : EndpointBaseAsync
    .WithRequest<ListSubscriptionPlansRequest>
    .WithActionResult<ListSubscriptionPlansResponse>
{
    private readonly ISubscriptionService _service;

    public SubscriptionPlansEndpoint(ISubscriptionService service) => _service = service;

    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(
        Summary = "Lists subscription plans",
        Description = "Lists the subscription plans the shop offers",
        OperationId = "subscriptions.plans",
        Tags = new[] { "SubscriptionEndpoints" })
    ]
    public override Task<ActionResult<ListSubscriptionPlansResponse>> HandleAsync(
        [FromRoute] ListSubscriptionPlansRequest request, CancellationToken cancellationToken = default) =>
        SubscriptionEndpointHelper.Run(this, async _ =>
        {
            var plans = await _service.GetPlansAsync(cancellationToken);
            return new ListSubscriptionPlansResponse(request.CorrelationId())
            {
                Plans = plans.Plans,
                Truncated = plans.Truncated
            };
        });
}

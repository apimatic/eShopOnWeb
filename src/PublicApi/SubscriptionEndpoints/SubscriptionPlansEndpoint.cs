using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using AutoMapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans available for purchase.
/// </summary>
[Authorize]
public class SubscriptionPlansEndpoint : EndpointBaseAsync
    .WithRequest<SubscriptionPlansRequest>
    .WithActionResult<SubscriptionPlansResponse>
{
    private readonly IMaxioSubscriptionService _subscriptionService;
    private readonly IMapper _mapper;

    public SubscriptionPlansEndpoint(IMaxioSubscriptionService subscriptionService, IMapper mapper)
    {
        _subscriptionService = subscriptionService;
        _mapper = mapper;
    }

    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(
        Summary = "Lists subscription plans",
        Description = "Lists the subscribable plans (products) in the configured Maxio product family, with price, billing interval and currency.",
        OperationId = "subscription-plans.list",
        Tags = new[] { "SubscriptionEndpoints" })
    ]
    // [FromQuery]: Ardalis binds request objects from the body by default, which makes GET
    // requests without a body fail with 415/400. This request carries no parameters.
    public override async Task<ActionResult<SubscriptionPlansResponse>> HandleAsync([FromQuery] SubscriptionPlansRequest request,
        CancellationToken cancellationToken = default)
    {
        var response = new SubscriptionPlansResponse(request.CorrelationId());

        var plans = await _subscriptionService.GetSubscriptionPlansAsync(cancellationToken);
        response.SubscriptionPlans.AddRange(plans.Select(_mapper.Map<SubscriptionPlanDto>));

        return response;
    }
}
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ListSubscriptionPlansResponse()
    {
    }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();

    /// <summary><c>false</c> when the listing stopped at a safety cap, so <see cref="Plans"/> may be missing entries.</summary>
    public bool IsComplete { get; set; }
}

/// <summary>
/// Lists the subscription plans on offer (the configured Maxio product family).
/// </summary>
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscriptionPlanListEndpoint : EndpointBaseAsync
    .WithoutRequest
    .WithActionResult<ListSubscriptionPlansResponse>
{
    private readonly ISubscriptionBillingService _billing;

    public SubscriptionPlanListEndpoint(ISubscriptionBillingService billing)
    {
        _billing = billing;
    }

    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(
        Summary = "Lists subscription plans",
        Description = "Lists the recurring plans a shopper can subscribe to.",
        OperationId = "subscriptions.plans.list",
        Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<ListSubscriptionPlansResponse>> HandleAsync(
        CancellationToken cancellationToken = default)
    {
        var catalog = await _billing.GetPlansAsync(cancellationToken);

        var response = new ListSubscriptionPlansResponse
        {
            Plans = catalog.Plans.Select(SubscriptionPlanDto.From).ToList(),
            IsComplete = catalog.IsComplete,
        };
        return Ok(response);
    }
}

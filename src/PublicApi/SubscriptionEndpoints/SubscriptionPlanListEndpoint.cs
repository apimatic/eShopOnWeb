using System;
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

public class SubscriptionPlanListEndpoint : EndpointBaseAsync
    .WithoutRequest
    .WithActionResult<SubscriptionPlansResponse>
{
    private readonly ISubscriptionBillingService _billingService;

    public SubscriptionPlanListEndpoint(ISubscriptionBillingService billingService)
    {
        _billingService = billingService;
    }

    [HttpGet("api/subscription-plans")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    [SwaggerOperation(
        Summary = "Lists available subscription plans",
        Description = "Lists available subscription plans from the configured Maxio product family",
        OperationId = "subscriptions.listPlans",
        Tags = new[] { "SubscriptionEndpoints" })
    ]
    public override async Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var correlationId = Guid.NewGuid();
        var result = await _billingService.GetPlansAsync(correlationId, cancellationToken);
        if (result.Failure is not null)
        {
            return SubscriptionEndpointMapping.ToActionResult(result.Failure);
        }

        var response = new SubscriptionPlansResponse(correlationId)
        {
            Truncated = result.Catalog!.Truncated
        };
        response.Plans.AddRange(result.Catalog.Plans.Select(SubscriptionEndpointMapping.MapPlan));
        return Ok(response);
    }
}

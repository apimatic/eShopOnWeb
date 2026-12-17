using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans available for enrollment.
/// </summary>
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscriptionPlansEndpoint : EndpointBaseAsync
    .WithoutRequest
    .WithActionResult<SubscriptionPlansResponse>
{
    private readonly IMaxioSubscriptionBillingService _billingService;

    public SubscriptionPlansEndpoint(IMaxioSubscriptionBillingService billingService)
    {
        _billingService = billingService;
    }

    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(
        Summary = "Lists available subscription plans",
        Description = "Lists the plans in the configured Maxio product family.",
        OperationId = "subscription.listPlans",
        Tags = new[] { "SubscriptionEndpoints" })
    ]
    public override async Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var catalog = await _billingService.ListPlansAsync(cancellationToken);
            var response = new SubscriptionPlansResponse
            {
                IsTruncated = catalog.IsTruncated,
                Plans = catalog.Plans.Select(SubscriptionDtoMapper.ToDto).ToList()
            };

            return Ok(response);
        }
        catch (MaxioSubscriptionBillingException ex)
        {
            return SubscriptionEndpointResults.ToErrorResult(ex);
        }
    }
}

using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class ListSubscriptionPlansEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<PlanCatalog>
{
    private readonly ISubscriptionBilling _billing;

    public ListSubscriptionPlansEndpoint(ISubscriptionBilling billing)
    {
        _billing = billing;
    }

    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available card-free plans", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<PlanCatalog>> HandleAsync(CancellationToken cancellationToken = default)
    {
        return await _billing.ListPlansAsync(cancellationToken);
    }
}

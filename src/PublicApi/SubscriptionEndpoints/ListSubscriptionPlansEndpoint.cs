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
public class ListSubscriptionPlansEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<SubscriptionPlansResponse>
{
    private readonly ISubscriptionService _billing;

    public ListSubscriptionPlansEndpoint(ISubscriptionService billing)
    {
        _billing = billing;
    }

    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available recurring plans", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        return new SubscriptionPlansResponse { Plans = await _billing.ListPlansAsync(cancellationToken) };
    }
}

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.PublicApi.Billing;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionPlansEndpoint : EndpointBaseAsync.WithoutRequest
    .WithActionResult<IReadOnlyList<SubscriptionPlanDto>>
{
    private readonly SubscriptionService _subscriptions;

    public SubscriptionPlansEndpoint(SubscriptionService subscriptions) => _subscriptions = subscriptions;

    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "Lists available subscription plans", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<IReadOnlyList<SubscriptionPlanDto>>> HandleAsync(
        CancellationToken cancellationToken = default)
    {
        return Ok(await _subscriptions.ListPlansAsync(cancellationToken));
    }
}

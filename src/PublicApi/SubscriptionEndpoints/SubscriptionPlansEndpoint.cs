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

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionPlansEndpoint(SubscriptionService subscriptions) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<IReadOnlyList<SubscriptionPlan>>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "Lists available subscription plans", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<IReadOnlyList<SubscriptionPlan>>> HandleAsync(CancellationToken cancellationToken = default)
    {
        return Ok(await subscriptions.ListPlansAsync(cancellationToken));
    }
}

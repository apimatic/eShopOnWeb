using System.Collections.Generic;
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
public class ListSubscriptionPlansEndpoint(ISubscriptionBilling billing) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<IReadOnlyList<SubscriptionPlan>>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List plans available without a card", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<IReadOnlyList<SubscriptionPlan>>> HandleAsync(
        CancellationToken cancellationToken = default)
    {
        return Ok(await billing.GetPlansAsync(cancellationToken));
    }
}

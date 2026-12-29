using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[TypeFilter(typeof(BillingExceptionFilter))]
public sealed class SubscriptionPlanListEndpoint(SubscriptionBilling billing) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<IReadOnlyList<SubscriptionPlanDto>>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "Lists available subscription plans", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<IReadOnlyList<SubscriptionPlanDto>>> HandleAsync(
        CancellationToken cancellationToken = default) =>
        Ok(await billing.ListPlansAsync(cancellationToken));
}

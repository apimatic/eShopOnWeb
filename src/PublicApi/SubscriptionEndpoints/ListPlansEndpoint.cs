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
public sealed class ListPlansEndpoint(ISubscriptionBilling billing)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<PlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<PlansResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        return new PlansResponse(await billing.ListPlansAsync(cancellationToken));
    }
}

public sealed record PlansResponse(IReadOnlyList<SubscriptionPlan> Plans);

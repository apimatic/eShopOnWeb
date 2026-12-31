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

public record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[BillingErrors]
[ResponseCache(NoStore = true)]
public class SubscriptionPlansEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<SubscriptionPlansResponse>
{
    private readonly ISubscriptionBilling _billing;

    public SubscriptionPlansEndpoint(ISubscriptionBilling billing) => _billing = billing;

    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", OperationId = "subscriptions.plans",
        Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(
        CancellationToken cancellationToken = default)
    {
        return new SubscriptionPlansResponse(await _billing.ListPlansAsync(cancellationToken));
    }
}

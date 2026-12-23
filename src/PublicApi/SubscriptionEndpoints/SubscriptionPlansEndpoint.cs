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

public class SubscriptionPlansResponse : BaseResponse
{
    public required IReadOnlyList<SubscriptionPlan> Plans { get; init; }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscriptionPlansEndpoint(ISubscriptionBilling billing) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<SubscriptionPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available recurring plans", OperationId = "subscriptions.plans",
        Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        return new SubscriptionPlansResponse { Plans = await billing.ListPlansAsync(cancellationToken) };
    }
}

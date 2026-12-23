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
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class ListPlansEndpoint(ISubscriptionBilling billing) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<ListPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "Browse available subscription plans", OperationId = "subscriptions.plans",
        Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<ListPlansResponse>> HandleAsync(CancellationToken cancellationToken = default)
        => new ListPlansResponse { Plans = await billing.ListPlansAsync(cancellationToken) };
}

public class ListPlansResponse : BaseResponse
{
    public required IReadOnlyList<SubscriptionPlan> Plans { get; init; }
}

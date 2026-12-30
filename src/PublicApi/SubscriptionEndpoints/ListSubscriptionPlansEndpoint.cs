using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ListSubscriptionPlansEndpoint(BillingEndpoint billing) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<SubscriptionPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "Lists available subscription plans", Tags = new[] { "SubscriptionEndpoints" })]
    public override Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        billing.RunAsync(HttpContext, (service, _, ct) => service.ListPlansAsync(ct), cancellationToken);
}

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
[ResponseCache(NoStore = true)]
public class ListPlansEndpoint(ISubscriptionBilling billing)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<ListPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<ListPlansResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        return new ListPlansResponse(await billing.GetPlansAsync(cancellationToken));
    }
}

using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class ListSubscriptionPlansEndpoint(ISubscriptionService service) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<ListSubscriptionPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available plans", OperationId = "subscriptions.plans",
        Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<ListSubscriptionPlansResponse>> HandleAsync(
        CancellationToken cancellationToken = default)
    {
        return new ListSubscriptionPlansResponse(await service.ListPlansAsync(cancellationToken));
    }
}

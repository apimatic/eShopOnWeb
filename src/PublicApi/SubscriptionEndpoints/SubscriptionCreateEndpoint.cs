using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[TypeFilter(typeof(BillingExceptionFilter))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscriptionCreateEndpoint(SubscriptionBilling billing) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDto>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(SubscriptionDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(SubscriptionDto), StatusCodes.Status200OK)]
    [SwaggerOperation(Summary = "Enrolls the signed-in shopper in a subscription plan", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscriptionDto>> HandleAsync(
        [FromBody] SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        var enrollment = await billing.SubscribeAsync(User, request.PlanHandle, cancellationToken);
        return StatusCode(enrollment.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK, enrollment.Subscription);
    }
}

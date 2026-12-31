using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[BillingFailureFilter]
public sealed class MySubscriptionsEndpoint(SubscriptionBilling billing)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List the signed-in shopper's subscriptions", Tags = new[] { "Subscriptions" })]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public override async Task<ActionResult<MySubscriptionsResponse>> HandleAsync(
        CancellationToken cancellationToken = default)
    {
        return Ok(new MySubscriptionsResponse(await billing.ListMySubscriptionsAsync(User, cancellationToken)));
    }
}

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
public sealed class ListMySubscriptionsEndpoint(BillingEndpoint billing) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "Lists the current user's subscriptions", Tags = new[] { "SubscriptionEndpoints" })]
    public override Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        billing.RunAsync(HttpContext, (service, user, ct) => service.ListSubscriptionsAsync(user, ct), cancellationToken);
}

using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscribeEndpoint(MaxioBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDetails>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribes the current shopper to a plan", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status202Accepted)]
    public override async Task<ActionResult<SubscriptionDetails>> HandleAsync(
        [FromBody] SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
            return Unauthorized();

        var subscription = await billing.SubscribeAsync(user, request.PlanHandle, cancellationToken);
        if (subscription is null)
            return NotFound();

        return subscription.State == "pending" ? Accepted("/api/my-subscriptions", subscription) : Ok(subscription);
    }
}

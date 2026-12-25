using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(Policy = SubscriptionAuthorization.Policy)]
[ServiceFilter(typeof(BillingErrorFilter))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscribeEndpoint(SubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<ShopperSubscription>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribe the signed-in shopper to a plan", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status201Created)]
    public override async Task<ActionResult<ShopperSubscription>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "A plan handle is required.");
        }

        var user = await users.FindByIdAsync(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        if (user is null) return Unauthorized();

        var (subscription, created) = await billing.SubscribeAsync(user, request.PlanHandle, cancellationToken);
        return created ? StatusCode(StatusCodes.Status201Created, subscription) : Ok(subscription);
    }
}

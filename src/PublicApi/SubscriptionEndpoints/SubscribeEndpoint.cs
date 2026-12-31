using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscribeEndpoint(SubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<ShopSubscription>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType<ShopSubscription>(StatusCodes.Status201Created)]
    [ProducesResponseType<ShopSubscription>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [SwaggerOperation(Summary = "Subscribes the caller to a plan", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<ShopSubscription>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        var (subscription, created) = await billing.SubscribeAsync(user, request.ProductHandle.Trim(), cancellationToken);
        if (subscription is null)
        {
            return Problem(statusCode: StatusCodes.Status404NotFound, detail: "That subscription plan is unavailable.");
        }

        return created ? CreatedAtRoute(MySubscriptionsEndpoint.RouteName, subscription) : Ok(subscription);
    }
}

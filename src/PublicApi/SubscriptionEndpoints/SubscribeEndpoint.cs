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

[Authorize(Policy = SubscriptionBilling.Policy)]
public sealed class SubscribeEndpoint(SubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<ShopperSubscription>
{
    [HttpPost("api/subscriptions")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status200OK)]
    [SwaggerOperation(Summary = "Subscribes the current shopper to a plan", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<ShopperSubscription>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 255)
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "A valid productHandle is required.");

        var user = await users.GetUserAsync(User);
        if (user is null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
            return Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "The account needs an email address to subscribe.");

        var result = await billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle, cancellationToken);
        if (result is null)
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "The subscription plan is not available.");

        var (subscription, created) = result.Value;
        return created ? StatusCode(StatusCodes.Status201Created, subscription) : Ok(subscription);
    }
}

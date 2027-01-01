using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = SubscriptionAuthentication.Scheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CreateSubscriptionEndpoint(SubscriptionBillingService billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<CreateSubscriptionRequest>.WithActionResult<ShopperSubscription>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status202Accepted)]
    [SwaggerOperation(Summary = "Subscribe to a plan or return the existing enrollment", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<ShopperSubscription>> HandleAsync([FromBody] CreateSubscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "An account email is required to subscribe.");
        }

        var enrollment = await billing.SubscribeAsync(user.Id, user.Email, request.PlanHandle, cancellationToken);
        if (enrollment is null)
        {
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "The requested subscription plan is unavailable.");
        }

        if (enrollment.Subscription.State == "pending")
        {
            Response.Headers.RetryAfter = "2";
            return Accepted("/api/my-subscriptions", enrollment.Subscription);
        }

        return enrollment.Created ? StatusCode(StatusCodes.Status201Created, enrollment.Subscription) : Ok(enrollment.Subscription);
    }
}

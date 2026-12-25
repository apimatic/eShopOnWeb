using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest(
    [Required, StringLength(255)] string PlanHandle,
    [StringLength(255)] string? FirstName,
    [StringLength(255)] string? LastName);

[Authorize(Policy = BillingResponseFilter.ShopperPolicy)]
[ServiceFilter(typeof(BillingResponseFilter))]
public sealed class SubscribeEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<ShopperSubscription>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status200OK)]
    [SwaggerOperation(Summary = "Enrolls the current shopper in a plan", OperationId = "subscriptions.subscribe", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<ShopperSubscription>> HandleAsync([FromBody] SubscribeRequest request,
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

        var shopper = new BillingShopper(user.Id, user.Email, request.FirstName?.Trim(), request.LastName?.Trim());
        var enrollment = await billing.SubscribeAsync(shopper, request.PlanHandle.Trim(), cancellationToken);
        if (enrollment is null)
        {
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "The subscription plan is unavailable.");
        }

        return enrollment.Created ? StatusCode(StatusCodes.Status201Created, enrollment.Subscription) : Ok(enrollment.Subscription);
    }
}

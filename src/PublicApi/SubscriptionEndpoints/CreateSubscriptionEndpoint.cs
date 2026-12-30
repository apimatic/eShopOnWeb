using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(Policy = SubscriptionBilling.AuthorizationPolicy)]
public sealed class CreateSubscriptionEndpoint : EndpointBaseAsync
    .WithRequest<CreateSubscriptionRequest>
    .WithActionResult<SubscriptionDetails>
{
    private readonly SubscriptionBilling _billing;
    private readonly UserManager<ApplicationUser> _users;

    public CreateSubscriptionEndpoint(SubscriptionBilling billing, UserManager<ApplicationUser> users)
    {
        _billing = billing;
        _users = users;
    }

    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status200OK)]
    [SwaggerOperation(Summary = "Subscribes the current shopper to a plan", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscriptionDetails>> HandleAsync(
        [FromBody] CreateSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Any(char.IsControl))
        {
            ModelState.AddModelError(nameof(request.PlanHandle), "Provide a valid plan handle.");
            return ValidationProblem(ModelState);
        }

        var user = await _users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        var (details, created) = await _billing.SubscribeAsync(user, request.PlanHandle, cancellationToken);
        return created ? StatusCode(StatusCodes.Status201Created, details) : Ok(details);
    }
}

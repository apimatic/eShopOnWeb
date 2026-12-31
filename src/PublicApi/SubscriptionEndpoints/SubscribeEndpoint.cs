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
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscribeEndpoint : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<ShopperSubscription>
{
    private readonly UserManager<ApplicationUser> _users;
    private readonly SubscriptionService _subscriptions;

    public SubscribeEndpoint(UserManager<ApplicationUser> users, SubscriptionService subscriptions)
    {
        _users = users;
        _subscriptions = subscriptions;
    }

    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribe to a plan or return the existing enrollment", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public override async Task<ActionResult<ShopperSubscription>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await _users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "An account email is required to subscribe.");
        }

        var result = await _subscriptions.SubscribeAsync(user.Id, user.Email, request.PlanHandle.Trim(), cancellationToken);
        if (result is null)
        {
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "This subscription plan is unavailable.");
        }

        return StatusCode(result.Value.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK, result.Value.Subscription);
    }
}

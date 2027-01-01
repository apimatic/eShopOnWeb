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
public sealed class SubscribeEndpoint : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDto>
{
    private readonly UserManager<ApplicationUser> _users;
    private readonly SubscriptionService _subscriptions;

    public SubscribeEndpoint(UserManager<ApplicationUser> users, SubscriptionService subscriptions)
    {
        _users = users;
        _subscriptions = subscriptions;
    }

    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(SubscriptionDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(SubscriptionDto), StatusCodes.Status200OK)]
    [SwaggerOperation(Summary = "Subscribes the signed-in shopper to a plan", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<SubscriptionDto>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await _users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        var enrollment = await _subscriptions.SubscribeAsync(user, request, cancellationToken);
        if (enrollment is null)
        {
            return Problem(statusCode: StatusCodes.Status404NotFound, detail: "This subscription plan is unavailable.");
        }

        var (subscription, created) = enrollment.Value;
        return created ? StatusCode(StatusCodes.Status201Created, subscription) : Ok(subscription);
    }
}

using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscribeRequest
{
    [Required]
    public string ProductHandle { get; init; } = string.Empty;
}

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscribeEndpoint : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDetails>
{
    private readonly SubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;

    public SubscribeEndpoint(SubscriptionService subscriptions, UserManager<ApplicationUser> users)
    {
        _subscriptions = subscriptions;
        _users = users;
    }

    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribes the signed-in shopper to a plan", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public override async Task<ActionResult<SubscriptionDetails>> HandleAsync(
        [FromBody] SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        var user = await _users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        var result = await _subscriptions.SubscribeAsync(user, request.ProductHandle.Trim(), cancellationToken);
        if (result is null)
        {
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "This subscription plan is unavailable.");
        }

        if (result.Value.Subscription.State == "pending")
        {
            Response.Headers.RetryAfter = "2";
            return StatusCode(StatusCodes.Status202Accepted, result.Value.Subscription);
        }

        return result.Value.Created
            ? StatusCode(StatusCodes.Status201Created, result.Value.Subscription)
            : Ok(result.Value.Subscription);
    }
}

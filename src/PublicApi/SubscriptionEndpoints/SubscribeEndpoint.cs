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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeEndpoint(UserManager<ApplicationUser> users, SubscriptionService subscriptions) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDetails>
{
    [HttpPost("api/subscriptions")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status200OK)]
    [SwaggerOperation(Summary = "Enroll in a subscription plan", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscriptionDetails>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "A billing email is required.");
        }

        var result = await subscriptions.SubscribeAsync(user, request.PlanHandle.Trim(), cancellationToken);
        if (result is null)
        {
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "The subscription plan is unavailable.");
        }

        return StatusCode(result.Value.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK,
            result.Value.Subscription);
    }
}

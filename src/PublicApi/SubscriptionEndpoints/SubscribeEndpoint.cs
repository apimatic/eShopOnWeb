using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscribeEndpoint(UserManager<ApplicationUser> users, ISubscriptionBilling billing)
    : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDetails>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Enrolls the caller in a recurring plan", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public override async Task<ActionResult<SubscriptionDetails>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        var user = await users.GetUserAsync(User);
        if (user is null)
            return Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
            return Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "An account email is required to subscribe.");

        var (subscription, created) = await billing.SubscribeAsync(user.Id, user.Email, request, cancellationToken);
        return created ? StatusCode(StatusCodes.Status201Created, subscription) : Ok(subscription);
    }
}

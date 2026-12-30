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

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscribeEndpoint(SubscriptionService subscriptions, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscriptionSummary>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType<SubscriptionSummary>(StatusCodes.Status201Created)]
    [ProducesResponseType<SubscriptionSummary>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [SwaggerOperation(Summary = "Subscribes the signed-in shopper to a plan", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<SubscriptionSummary>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request?.PlanHandle))
        {
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "A plan handle is required.");
        }

        var user = await users.GetUserAsync(User);
        if (user == null)
        {
            return Unauthorized();
        }

        var (subscription, created) = await subscriptions.SubscribeAsync(user, request.PlanHandle, cancellationToken);
        if (subscription == null)
        {
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "This subscription plan is unavailable.");
        }

        return created ? StatusCode(StatusCodes.Status201Created, subscription) : Ok(subscription);
    }
}

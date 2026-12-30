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
public sealed class CreateSubscriptionEndpoint(SubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<CreateSubscriptionRequest>.WithActionResult<CreateSubscriptionResponse>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(CreateSubscriptionResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(CreateSubscriptionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [SwaggerOperation(Summary = "Subscribes the current shopper to a plan", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<CreateSubscriptionResponse>> HandleAsync(
        [FromBody] CreateSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        var (subscription, created) = await billing.SubscribeAsync(user, request.PlanHandle.Trim(), cancellationToken);
        return StatusCode(created ? StatusCodes.Status201Created : StatusCodes.Status200OK,
            new CreateSubscriptionResponse(subscription));
    }
}

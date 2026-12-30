using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ServiceFilter(typeof(BillingExceptionFilter))]
public sealed class SubscribeEndpoint(ISubscriptionBillingService billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDto>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribe to a plan", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType<SubscriptionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<SubscriptionDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public override async Task<ActionResult<SubscriptionDto>> HandleAsync(
        [FromBody] SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        var (subscription, created) = await billing.SubscribeAsync(user, request.PlanHandle, cancellationToken);
        return StatusCode(created ? StatusCodes.Status201Created : StatusCodes.Status200OK, subscription);
    }
}

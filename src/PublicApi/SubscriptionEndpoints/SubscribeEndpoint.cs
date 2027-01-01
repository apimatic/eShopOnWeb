using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ServiceFilter(typeof(BillingExceptionFilter))]
public sealed class SubscribeEndpoint(MaxioSubscriptionBilling billing, UserManager<ApplicationUser> users)
    : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscribeResponse>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(SubscribeResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(SubscribeResponse), StatusCodes.Status200OK)]
    [SwaggerOperation(Summary = "Subscribe to a plan", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<SubscribeResponse>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request?.PlanHandle))
        {
            return BadRequest(new ProblemDetails { Title = "A plan handle is required." });
        }

        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return UnprocessableEntity(new ProblemDetails { Title = "Add an email address to your account before subscribing." });
        }

        // eShopOnWeb collects an email address at registration and has no name fields.
        var name = user.Email.Split('@', 2)[0];
        var enrollment = await billing.SubscribeAsync(user.Id, user.Email, name, request.PlanHandle.Trim(), cancellationToken);
        if (enrollment is null)
        {
            return NotFound(new ProblemDetails { Title = "The requested plan is unavailable for signup." });
        }

        var response = new SubscribeResponse(enrollment.Subscription);
        return enrollment.Created ? CreatedAtRoute(MySubscriptionsEndpoint.RouteName, response)
            : Ok(response);
    }
}

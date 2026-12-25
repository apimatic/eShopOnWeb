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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[TypeFilter(typeof(BillingExceptionFilter))]
public sealed class SubscribeEndpoint(MaxioBillingService billing, UserManager<ApplicationUser> users)
    : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<BillingSubscription>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(BillingSubscription), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(BillingSubscription), StatusCodes.Status200OK)]
    [SwaggerOperation(Summary = "Enrolls the caller in a Maxio subscription plan", OperationId = "subscriptions.subscribe", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<BillingSubscription>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null) return Unauthorized();
        var enrollment = await billing.SubscribeAsync(user.Id, user.Email, request.PlanHandle, cancellationToken);
        return StatusCode(enrollment.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK, enrollment.Subscription);
    }
}

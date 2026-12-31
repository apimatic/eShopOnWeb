using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

[ApiController]
[SubscriptionEndpoint]
[TypeFilter(typeof(BillingExceptionFilter))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class SubscribeEndpoint(SubscriptionService service, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDetails>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType<SubscriptionDetails>(StatusCodes.Status200OK)]
    [ProducesResponseType<SubscriptionDetails>(StatusCodes.Status201Created)]
    [SwaggerOperation(Summary = "Subscribe to a plan", OperationId = "subscriptions.create", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<SubscriptionDetails>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        var result = await service.SubscribeAsync(user, request.PlanHandle, cancellationToken);
        return result.Created ? StatusCode(StatusCodes.Status201Created, result.Subscription) : Ok(result.Subscription);
    }
}

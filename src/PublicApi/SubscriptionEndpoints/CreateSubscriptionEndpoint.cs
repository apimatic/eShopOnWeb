using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class CreateSubscriptionEndpoint(BillingEndpoint billing) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDetails>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Enrolls the current user in a subscription plan", Tags = new[] { "SubscriptionEndpoints" })]
    public override Task<ActionResult<SubscriptionDetails>> HandleAsync(
        [FromBody] SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Task.FromResult<ActionResult<SubscriptionDetails>>(BadRequest(new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "A plan handle is required."
            }));
        }

        return billing.RunAsync(HttpContext, (service, user, ct) =>
        {
            if (string.IsNullOrWhiteSpace(user.Email))
            {
                throw new BillingException(StatusCodes.Status422UnprocessableEntity, "An account email is required to subscribe.");
            }

            return service.SubscribeAsync(user, request.PlanHandle, ct);
        }, cancellationToken);
    }
}

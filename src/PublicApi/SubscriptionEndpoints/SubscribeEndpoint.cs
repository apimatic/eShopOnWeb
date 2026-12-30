using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscribeEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users)
    : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscribeResponse>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(SubscribeResponse), 201)]
    [ProducesResponseType(typeof(SubscribeResponse), 200)]
    [SwaggerOperation(Summary = "Enroll in a plan or return the existing enrollment", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscribeResponse>> HandleAsync(SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var shopper = await users.GetUserAsync(User);
        if (shopper == null)
        {
            return Unauthorized();
        }
        if (string.IsNullOrWhiteSpace(shopper.Email))
        {
            return Problem(statusCode: 422, title: "A shopper email address is required for billing.");
        }

        var enrollment = await billing.SubscribeAsync(shopper.Id, shopper.Email, request.ProductHandle, cancellationToken);
        var response = new SubscribeResponse(request.CorrelationId(), enrollment.Subscription);
        return enrollment.Created ? Created("/api/my-subscriptions", response) : Ok(response);
    }
}

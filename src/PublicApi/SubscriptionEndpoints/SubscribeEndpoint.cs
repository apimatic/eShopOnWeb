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
public class SubscribeEndpoint : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscribeResponse>
{
    private readonly ISubscriptionBilling _billing;
    private readonly UserManager<ApplicationUser> _users;

    public SubscribeEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users)
    {
        _billing = billing;
        _users = users;
    }

    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Enroll in a plan or return the existing subscription", OperationId = "subscriptions.create", Tags = new[] { "SubscriptionEndpoints" })]
    [ProducesResponseType(typeof(SubscribeResponse), 201)]
    [ProducesResponseType(typeof(SubscribeResponse), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(404)]
    public override async Task<ActionResult<SubscribeResponse>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await _users.GetUserAsync(User);
        if (user is null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email)) return Problem(statusCode: 422, title: "An account email is required.");

        var result = await _billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle, cancellationToken);
        if (result is null) return Problem(statusCode: 404, title: "Plan not available.");
        var response = new SubscribeResponse(request, result.Subscription);
        return result.Created ? Created("/api/my-subscriptions", response) : Ok(response);
    }
}

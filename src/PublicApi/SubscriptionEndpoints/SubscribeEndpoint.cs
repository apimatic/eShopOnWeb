using System.ComponentModel.DataAnnotations;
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
    [ProducesResponseType(typeof(SubscribeResponse), 201)]
    [ProducesResponseType(typeof(SubscribeResponse), 200)]
    [SwaggerOperation(Summary = "Enroll in a plan or return the existing enrollment", OperationId = "subscriptions.subscribe",
        Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscribeResponse>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await _users.GetUserAsync(User);
        if (user == null)
            return Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
            return Problem(statusCode: 422, title: "An account email is required to subscribe.");

        var enrollment = await _billing.SubscribeAsync(user.Id, user.Email, request.PlanHandle.Trim(), cancellationToken);
        var response = new SubscribeResponse { Subscription = enrollment.Subscription };
        return enrollment.Created ? Created("/api/my-subscriptions", response) : Ok(response);
    }
}

public class SubscribeRequest : BaseRequest
{
    [Required]
    public string PlanHandle { get; init; } = string.Empty;
}

public class SubscribeResponse : BaseResponse
{
    public required ShopperSubscription Subscription { get; init; }
}

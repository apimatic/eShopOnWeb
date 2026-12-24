using System;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeEndpoint : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscribeResponse>
{
    private readonly ISubscriptionBilling _billing;
    private readonly UserManager<ApplicationUser> _users;

    public SubscribeEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users)
    {
        _billing = billing;
        _users = users;
    }

    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(SubscribeResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(SubscribeResponse), StatusCodes.Status200OK)]
    [SwaggerOperation(Summary = "Enroll once in a plan by its handle", OperationId = "subscriptions.subscribe", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscribeResponse>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await _users.GetUserAsync(User);
        if (user == null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email)) return Problem(statusCode: 422, title: "An account email is required.");

        var enrollment = await _billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle.Trim(), cancellationToken);
        var response = new SubscribeResponse(request.CorrelationId()) { Subscription = enrollment.Subscription };
        return enrollment.Created ? StatusCode(StatusCodes.Status201Created, response) : Ok(response);
    }
}

public class SubscribeRequest : BaseRequest
{
    [Required, StringLength(255)]
    public string ProductHandle { get; set; } = string.Empty;
}

public class SubscribeResponse : BaseResponse
{
    public SubscribeResponse() { }
    public SubscribeResponse(Guid correlationId) : base(correlationId) { }
    public required ShopperSubscription Subscription { get; init; }
}

using System;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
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
public class SubscribeEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscribeResponse>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Enroll in a plan or return the existing subscription", Tags = new[] { "SubscriptionEndpoints" })]
    [ProducesResponseType(typeof(SubscribeResponse), 201)]
    [ProducesResponseType(typeof(SubscribeResponse), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(404)]
    [ProducesResponseType(422)]
    public override async Task<ActionResult<SubscribeResponse>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var shopper = await users.GetUserAsync(User);
        if (shopper == null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(shopper.Email)) return UnprocessableEntity("An account email is required.");

        var enrollment = await billing.SubscribeAsync(shopper.Id, shopper.Email, request.ProductHandle, cancellationToken);
        var response = new SubscribeResponse(request.CorrelationId()) { Subscription = enrollment.Subscription };
        return enrollment.Created ? Created("/api/my-subscriptions", response) : Ok(response);
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class SubscribeRequest : BaseRequest
{
    [Required]
    public string ProductHandle { get; init; } = string.Empty;
}

public class SubscribeResponse(Guid correlationId) : BaseResponse(correlationId)
{
    public required Subscription Subscription { get; init; }
}

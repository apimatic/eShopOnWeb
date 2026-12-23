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

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class SubscribeRequest : BaseRequest
{
    [Required]
    public string ProductHandle { get; init; } = string.Empty;
}

public class SubscribeResponse(Guid correlationId) : BaseResponse(correlationId)
{
    public required SubscriptionDetails Subscription { get; init; }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscribeEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscribeResponse>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Enroll in a plan or return the existing enrollment",
        OperationId = "subscriptions.subscribe", Tags = new[] { "SubscriptionEndpoints" })]
    [ProducesResponseType(typeof(SubscribeResponse), 201)]
    [ProducesResponseType(typeof(SubscribeResponse), 200)]
    public override async Task<ActionResult<SubscribeResponse>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var shopper = await users.FindShopperAsync(User);
        if (shopper == null)
            return Unauthorized();
        if (string.IsNullOrWhiteSpace(shopper.Email))
            return UnprocessableEntity(new ProblemDetails { Title = "An account email is required for billing." });

        var result = await billing.SubscribeAsync(shopper.Id, shopper.Email, request.ProductHandle.Trim(), cancellationToken);
        var response = new SubscribeResponse(request.CorrelationId()) { Subscription = result.Subscription };
        return result.Created ? Created("/api/my-subscriptions", response) : Ok(response);
    }
}

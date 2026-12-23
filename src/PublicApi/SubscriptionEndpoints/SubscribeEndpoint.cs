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
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class SubscribeEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users)
    : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscribeResponse>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(SubscribeResponse), 201)]
    [ProducesResponseType(typeof(SubscribeResponse), 200)]
    [SwaggerOperation(Summary = "Subscribe or return the existing enrollment", OperationId = "subscriptions.subscribe",
        Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscribeResponse>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user == null)
            return Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
            return UnprocessableEntity(new ProblemDetails { Title = "Billing requires an account email." });

        var result = await billing.SubscribeAsync(user.Id, user.Email, request.PlanHandle, cancellationToken);
        var response = new SubscribeResponse(request) { Subscription = result.Subscription };
        return result.Created ? Created("/api/my-subscriptions", response) : Ok(response);
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class SubscribeRequest : BaseRequest
{
    [Required, StringLength(255)]
    public string PlanHandle { get; init; } = "";
}

public class SubscribeResponse(SubscribeRequest request) : BaseResponse(request.CorrelationId())
{
    public required Subscription Subscription { get; init; }
}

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

public class SubscribeRequest : BaseRequest
{
    [Required]
    public string ProductHandle { get; init; } = string.Empty;
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscribeEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<Subscription>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Enroll in a plan or return the current enrollment", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(Subscription), 201)]
    [ProducesResponseType(typeof(Subscription), 200)]
    public override async Task<ActionResult<Subscription>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user == null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
            return Problem(statusCode: 422, title: "The account needs an email address to subscribe.");

        var result = await billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle.Trim(), cancellationToken);
        return result.Created ? Created("/api/my-subscriptions", result.Subscription) : Ok(result.Subscription);
    }
}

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
public sealed class SubscribeEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscribeResponse>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(SubscribeResponse), 201)]
    [ProducesResponseType(typeof(SubscribeResponse), 200)]
    [SwaggerOperation(Summary = "Enroll in a plan or return the current enrollment", OperationId = "subscriptions.subscribe", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscribeResponse>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user == null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email)) return UnprocessableEntity("Your account needs an email address.");

        var customer = new BillingCustomer(user.Id, user.Email,
            string.IsNullOrWhiteSpace(request.FirstName) ? "eShop" : request.FirstName.Trim(),
            string.IsNullOrWhiteSpace(request.LastName) ? "Shopper" : request.LastName.Trim());
        var result = await billing.SubscribeAsync(customer, request.PlanHandle.Trim(), cancellationToken);
        var response = new SubscribeResponse(request.CorrelationId(), result.Subscription);
        return result.Created ? Created("/api/my-subscriptions", response) : Ok(response);
    }
}

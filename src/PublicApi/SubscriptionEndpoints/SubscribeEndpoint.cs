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
    [SwaggerOperation(Summary = "Enroll once per shopper and plan, billed by invoice", Tags = new[] { "SubscriptionEndpoints" })]
    [ProducesResponseType(typeof(SubscribeResponse), 201)]
    [ProducesResponseType(typeof(SubscribeResponse), 200)]
    [ProducesResponseType(404)]
    [ProducesResponseType(422)]
    public override async Task<ActionResult<SubscribeResponse>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user == null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email)) return Problem(statusCode: 422, title: "An account email is required.");

        // Identity has no name fields; new Maxio customers require both. Names never identify the account.
        var customer = new BillingCustomer(user.Id, user.Email, request.FirstName.Trim(), request.LastName.Trim());
        var enrollment = await billing.SubscribeAsync(customer, request.ProductHandle, cancellationToken);
        if (enrollment == null) return NotFound();

        var response = new SubscribeResponse(request.CorrelationId()) { Subscription = enrollment.Subscription };
        return enrollment.Created ? Created("/api/my-subscriptions", response) : Ok(response);
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class SubscribeRequest : BaseRequest
{
    [Required, StringLength(255)]
    public string ProductHandle { get; set; } = "";

    [Required, StringLength(100)]
    public string FirstName { get; set; } = "eShop";

    [Required, StringLength(100)]
    public string LastName { get; set; } = "Shopper";
}

public class SubscribeResponse(Guid correlationId) : BaseResponse(correlationId)
{
    public required Subscription Subscription { get; init; }
}

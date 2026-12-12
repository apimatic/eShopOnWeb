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
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>The <c>handle</c> of a plan from <c>GET /api/subscription-plans</c>.</summary>
    [Required]
    public string PlanHandle { get; set; } = string.Empty;
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>
    /// <c>true</c> when this request enrolled the shopper; <c>false</c> when they already held this plan (a repeated
    /// or concurrent request), in which case the existing subscription is returned.
    /// </summary>
    public bool Created { get; set; }
}

/// <summary>
/// Subscribes the authenticated shopper to a plan. Idempotent per shopper and plan: a double-click, a retry or a
/// concurrent request returns the same subscription and never creates a second customer or subscription.
/// </summary>
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class CreateSubscriptionEndpoint : EndpointBaseAsync
    .WithRequest<CreateSubscriptionRequest>
    .WithActionResult<CreateSubscriptionResponse>
{
    private readonly ISubscriptionBillingService _billing;
    private readonly UserManager<ApplicationUser> _userManager;

    public CreateSubscriptionEndpoint(ISubscriptionBillingService billing, UserManager<ApplicationUser> userManager)
    {
        _billing = billing;
        _userManager = userManager;
    }

    [HttpPost("api/subscriptions")]
    [SwaggerOperation(
        Summary = "Subscribes the caller to a plan",
        Description = "Ensures a billing customer exists for the caller and enrolls them in the plan. " +
                      "Returns 201 when enrolled by this request and 200 when the caller already held the plan.",
        OperationId = "subscriptions.create",
        Tags = new[] { "SubscriptionEndpoints" })]
    [ProducesResponseType(typeof(CreateSubscriptionResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(CreateSubscriptionResponse), StatusCodes.Status200OK)]
    public override async Task<ActionResult<CreateSubscriptionResponse>> HandleAsync(
        [FromBody] CreateSubscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return BadRequest("planHandle is required.");
        }

        // The caller's identity comes from the token; their email comes from the account it names.
        var userName = User.Identity?.Name;
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return Unauthorized();
        }

        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
        {
            return BadRequest("The account has no email address, which billing requires.");
        }

        var result = await _billing.SubscribeAsync(new Subscriber(userName!, email), request.PlanHandle, cancellationToken);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = SubscriptionDto.From(result.Subscription),
            Created = result.Created,
        };

        return result.Created
            ? Created("/api/my-subscriptions", response)
            : Ok(response);
    }
}

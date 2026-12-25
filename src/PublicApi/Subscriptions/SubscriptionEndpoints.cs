using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ListSubscriptionPlansEndpoint : EndpointBaseAsync.WithoutRequest
    .WithActionResult<IReadOnlyList<SubscriptionPlan>>
{
    private readonly ISubscriptionBilling _billing;

    public ListSubscriptionPlansEndpoint(ISubscriptionBilling billing) => _billing = billing;

    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<IReadOnlyList<SubscriptionPlan>>> HandleAsync(
        CancellationToken cancellationToken = default) =>
        Ok(await _billing.ListPlansAsync(cancellationToken));
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscribeEndpoint : EndpointBaseAsync.WithRequest<SubscribeRequest>
    .WithActionResult<SubscriptionDetails>
{
    private readonly UserManager<ApplicationUser> _users;

    private readonly ISubscriptionBilling _billing;

    public SubscribeEndpoint(UserManager<ApplicationUser> users, ISubscriptionBilling billing)
    {
        _users = users;
        _billing = billing;
    }

    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribe to a plan", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status201Created)]
    public override async Task<ActionResult<SubscriptionDetails>> HandleAsync(
        [FromBody] SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        var user = await _users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request?.PlanHandle) || request.PlanHandle.Length > 255)
        {
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "A valid planHandle is required.");
        }

        var result = await _billing.SubscribeAsync(user, request.PlanHandle, cancellationToken);
        return result is null
            ? Problem(statusCode: StatusCodes.Status404NotFound, title: "This subscription plan is not available.")
            : StatusCode(result.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK, result.Subscription);
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ListMySubscriptionsEndpoint : EndpointBaseAsync.WithoutRequest
    .WithActionResult<IReadOnlyList<SubscriptionDetails>>
{
    private readonly UserManager<ApplicationUser> _users;

    private readonly ISubscriptionBilling _billing;

    public ListMySubscriptionsEndpoint(UserManager<ApplicationUser> users, ISubscriptionBilling billing)
    {
        _users = users;
        _billing = billing;
    }

    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List the caller's subscriptions", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<IReadOnlyList<SubscriptionDetails>>> HandleAsync(
        CancellationToken cancellationToken = default)
    {
        var user = await _users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        return Ok(await _billing.ListSubscriptionsAsync(user.Id, cancellationToken));
    }
}

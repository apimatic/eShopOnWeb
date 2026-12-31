using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = BillingConfiguration.AuthenticationScheme)]
[ServiceFilter(typeof(BillingExceptionFilter))]
public sealed class SubscriptionPlansEndpoint(SubscriptionBillingService billing) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<IReadOnlyList<SubscriptionPlan>>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<IReadOnlyList<SubscriptionPlan>>> HandleAsync(
        CancellationToken cancellationToken = default) =>
        Ok(await billing.ListPlansAsync(cancellationToken));
}

[Authorize(AuthenticationSchemes = BillingConfiguration.AuthenticationScheme)]
[ServiceFilter(typeof(BillingExceptionFilter))]
public sealed class SubscribeEndpoint(SubscriptionBillingService billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDetails>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Enroll in an available subscription plan", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public override async Task<ActionResult<SubscriptionDetails>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!ModelState.IsValid)
        {
            return ValidationProblem(ModelState);
        }

        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        var result = await billing.SubscribeAsync(user, request.PlanHandle, cancellationToken);
        return StatusCode(result.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK, result.Subscription);
    }
}

[Authorize(AuthenticationSchemes = BillingConfiguration.AuthenticationScheme)]
[ServiceFilter(typeof(BillingExceptionFilter))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MySubscriptionsEndpoint(SubscriptionBillingService billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<IReadOnlyList<SubscriptionDetails>>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List subscriptions for the authenticated shopper", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<IReadOnlyList<SubscriptionDetails>>> HandleAsync(
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        return Ok(await billing.ListSubscriptionsAsync(user.Id, cancellationToken));
    }
}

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

namespace Microsoft.eShopWeb.PublicApi.Billing;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ListSubscriptionPlansEndpoint(SubscriptionBilling billing) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<SubscriptionPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        Ok(await billing.ListPlansAsync(cancellationToken));
}

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscribeEndpoint(SubscriptionBilling billing, UserManager<ApplicationUser> userManager) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDetails>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType<SubscriptionDetails>(StatusCodes.Status201Created)]
    [ProducesResponseType<SubscriptionDetails>(StatusCodes.Status200OK)]
    [SwaggerOperation(Summary = "Subscribe the signed-in shopper to a plan", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<SubscriptionDetails>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var shopper = await userManager.GetUserAsync(User);
        if (shopper is null)
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(shopper.Email))
        {
            return Problem("An email address is required to subscribe.", statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        var (subscription, created) = await billing.SubscribeAsync(shopper, request.PlanHandle, cancellationToken);
        return StatusCode(created ? StatusCodes.Status201Created : StatusCodes.Status200OK, subscription);
    }
}

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ListMySubscriptionsEndpoint(SubscriptionBilling billing, UserManager<ApplicationUser> userManager) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List subscriptions for the signed-in shopper", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var shopper = await userManager.GetUserAsync(User);
        if (shopper is null)
        {
            return Unauthorized();
        }

        return Ok(await billing.ListSubscriptionsAsync(shopper.Id, cancellationToken));
    }
}

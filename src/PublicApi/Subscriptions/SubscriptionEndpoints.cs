using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscriptionEndpoints : ControllerBase
{
    private SubscriptionSignupService Billing => HttpContext.RequestServices.GetRequiredService<SubscriptionSignupService>();
    private string? ShopperId => User.FindFirstValue(ClaimTypes.NameIdentifier);

    [HttpGet("api/subscription-plans")]
    [ProducesResponseType(typeof(SubscriptionPlansResponse), 200)]
    [SwaggerOperation(Summary = "Lists available recurring subscription plans", Tags = new[] { "Subscriptions" })]
    public Task<IActionResult> GetPlans(CancellationToken ct) => RunAsync(async () =>
    {
        if (string.IsNullOrEmpty(ShopperId)) return Unauthorized();
        return Ok(await Billing.GetPlansAsync(ct));
    });

    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(BillingSubscription), 201)]
    [ProducesResponseType(typeof(BillingSubscription), 200)]
    [ProducesResponseType(typeof(PendingSubscription), 202)]
    [SwaggerOperation(Summary = "Enrolls the authenticated shopper in a plan", Tags = new[] { "Subscriptions" })]
    public Task<IActionResult> Subscribe([FromBody] SubscribeRequest request, [FromServices] UserManager<ApplicationUser> users,
        CancellationToken ct) => RunAsync(async () =>
    {
        if (ShopperId is not { Length: > 0 } shopperId || await users.FindByIdAsync(shopperId) is not { } shopper)
            return Unauthorized();
        var result = await Billing.SubscribeAsync(shopper, request, ct);
        if (result.Subscription == null)
        {
            Response.Headers.RetryAfter = "2";
            return AcceptedAtAction(nameof(GetMine), new PendingSubscription("pending_confirmation", request.PlanHandle));
        }
        return result.Created ? CreatedAtAction(nameof(GetMine), result.Subscription) : Ok(result.Subscription);
    });

    [HttpGet("api/my-subscriptions")]
    [ProducesResponseType(typeof(MySubscriptionsResponse), 200)]
    [SwaggerOperation(Summary = "Lists the authenticated shopper's Maxio subscriptions", Tags = new[] { "Subscriptions" })]
    public Task<IActionResult> GetMine([FromServices] UserManager<ApplicationUser> users, CancellationToken ct) => RunAsync(async () =>
    {
        if (ShopperId is not { Length: > 0 } shopperId || await users.FindByIdAsync(shopperId) == null)
            return Unauthorized();
        return Ok(await Billing.GetSubscriptionsAsync(shopperId, ct));
    });

    private async Task<IActionResult> RunAsync(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (BillingException ex) { return Problem(statusCode: ex.Status, detail: ex.Message); }
    }
}

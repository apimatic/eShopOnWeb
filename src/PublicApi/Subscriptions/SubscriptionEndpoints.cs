using System;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public abstract class BillingEndpoint : ControllerBase
{
    private protected async Task<ActionResult<T>> ForShopperAsync<T>(
        Func<SubscriptionEnrollment, ApplicationUser, CancellationToken, Task<ActionResult<T>>> handle, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var users = HttpContext.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var shopper = await users.GetUserAsync(User);
        if (shopper is null)
            return Unauthorized();
        try
        {
            return await handle(HttpContext.RequestServices.GetRequiredService<SubscriptionEnrollment>(), shopper, deadline.Token);
        }
        catch (BillingException ex)
        {
            return Problem(statusCode: ex.Status, title: ex.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Problem(statusCode: 503, title: "The billing request timed out.");
        }
    }
}

public sealed class SubscriptionPlansEndpoint : BillingEndpoint
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List subscription plans offered to shoppers", Tags = new[] { "Subscriptions" })]
    public Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(CancellationToken ct) =>
        ForShopperAsync<SubscriptionPlansResponse>(async (billing, _, token) => await billing.ListPlansAsync(token), ct);
}

public sealed record SubscribeRequest([Required, MaxLength(200)] string ProductHandle);
public sealed record SubscribeResponse(ShopperSubscription? Subscription, bool Pending);

public sealed class CreateSubscriptionEndpoint : BillingEndpoint
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribe the authenticated shopper to an offered plan", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(SubscribeResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(SubscribeResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(SubscribeResponse), StatusCodes.Status202Accepted)]
    public Task<ActionResult<SubscribeResponse>> HandleAsync([FromBody] SubscribeRequest request, CancellationToken ct) =>
        ForShopperAsync<SubscribeResponse>(async (billing, shopper, token) =>
        {
            if (!ModelState.IsValid)
                return ValidationProblem(ModelState);
            if (string.IsNullOrWhiteSpace(request?.ProductHandle) || request.ProductHandle.Length > 200)
                return Problem(statusCode: 400, title: "A valid product handle is required.");

            var result = await billing.SubscribeAsync(shopper, request.ProductHandle, token);
            var response = new SubscribeResponse(result.Subscription, result.Subscription is null);
            if (response.Pending)
            {
                Response.Headers.RetryAfter = "3";
                return Accepted("/api/my-subscriptions", response);
            }
            return result.Created ? Created("/api/my-subscriptions", response) : Ok(response);
        }, ct);
}

public sealed class MySubscriptionsEndpoint : BillingEndpoint
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List the authenticated shopper's subscriptions", Tags = new[] { "Subscriptions" })]
    public Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken ct) =>
        ForShopperAsync<MySubscriptionsResponse>(async (billing, shopper, token) => await billing.ListMineAsync(shopper.Id, token), ct);
}

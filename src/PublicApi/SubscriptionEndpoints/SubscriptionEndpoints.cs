using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ListSubscriptionPlansEndpoint(ISubscriptionBilling billing, SubscriptionEndpointSupport support)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<IReadOnlyList<SubscriptionPlan>>
{
    [HttpGet("api/subscription-plans")]
    public override Task<ActionResult<IReadOnlyList<SubscriptionPlan>>> HandleAsync(CancellationToken cancellationToken = default) =>
        support.RunAsync<IReadOnlyList<SubscriptionPlan>>(async () => Ok(await billing.ListPlansAsync(cancellationToken)));
}

public sealed record SubscribeRequest([Required, StringLength(255)] string PlanHandle);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscribeEndpoint(ISubscriptionBilling billing, SubscriptionEndpointSupport support, UserManager<ApplicationUser> users)
    : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<ShopperSubscription>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType<ShopperSubscription>(StatusCodes.Status201Created)]
    [ProducesResponseType<ShopperSubscription>(StatusCodes.Status200OK)]
    [ProducesResponseType<ShopperSubscription>(StatusCodes.Status202Accepted)]
    public override Task<ActionResult<ShopperSubscription>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default) => support.RunAsync<ShopperSubscription>(async () =>
    {
        var shopper = await users.GetUserAsync(User);
        if (shopper is null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(shopper.Email))
            return UnprocessableEntity(new ProblemDetails { Title = "The account needs an email address to subscribe.", Status = 422 });

        var enrollment = await billing.SubscribeAsync(new BillingShopper(shopper.Id, shopper.Email), request.PlanHandle.Trim(), cancellationToken);
        if (enrollment is null) return NotFound(new ProblemDetails { Title = "Subscription plan not found.", Status = 404 });
        if (enrollment.Subscription.State == "pending")
            return Accepted("/api/my-subscriptions", enrollment.Subscription);
        return StatusCode(enrollment.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK, enrollment.Subscription);
    });
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ListMySubscriptionsEndpoint(ISubscriptionBilling billing, SubscriptionEndpointSupport support, UserManager<ApplicationUser> users)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<IReadOnlyList<ShopperSubscription>>
{
    [HttpGet("api/my-subscriptions")]
    public override Task<ActionResult<IReadOnlyList<ShopperSubscription>>> HandleAsync(CancellationToken cancellationToken = default) =>
        support.RunAsync<IReadOnlyList<ShopperSubscription>>(async () =>
        {
            var shopper = await users.GetUserAsync(User);
            if (shopper is null) return Unauthorized();
            return Ok(await billing.ListSubscriptionsAsync(shopper.Id, cancellationToken));
        });
}

public sealed class SubscriptionEndpointSupport(JwtSigningKey signingKey, IHostEnvironment environment)
{
    public async Task<ActionResult<T>> RunAsync<T>(Func<Task<ActionResult<T>>> action)
    {
        // The existing reference-app signing key is public. It must not authorize real billing.
        if (!signingKey.IsPrivate && !environment.IsDevelopment())
            return Problem(503, "Subscription billing is unavailable.");

        try
        {
            return await action();
        }
        catch (SubscriptionBillingException error)
        {
            return error.Failure switch
            {
                BillingFailure.Rejected => Problem(422, "The billing provider could not accept this enrollment."),
                BillingFailure.Unavailable => Problem(503, "Subscription billing is unavailable."),
                BillingFailure.Timeout => Problem(504, "The billing provider timed out."),
                _ => Problem(502, "The billing provider could not complete the request.")
            };
        }
    }

    private static ObjectResult Problem(int status, string title) => new(new ProblemDetails { Status = status, Title = title })
    {
        StatusCode = status
    };
}

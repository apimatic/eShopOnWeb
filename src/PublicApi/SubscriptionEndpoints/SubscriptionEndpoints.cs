using System;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[TypeFilter(typeof(SubscriptionErrorFilter))]
public sealed class SubscriptionPlansEndpoint(SubscriptionBilling billing) : EndpointBaseAsync
    .WithoutRequest
    .WithActionResult<SubscriptionPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "Lists available subscription plans", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(
        CancellationToken cancellationToken = default)
    {
        using var budget = SubscriptionRequestBudget.ForRead(cancellationToken);
        var plans = await billing.ListPlansAsync(budget.Token);
        return Ok(new SubscriptionPlansResponse(plans));
    }
}

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[TypeFilter(typeof(SubscriptionErrorFilter))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscribeEndpoint(SubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>
    .WithActionResult<SubscriptionDto>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(SubscriptionDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(SubscriptionDto), StatusCodes.Status200OK)]
    [SwaggerOperation(Summary = "Subscribes the signed-in shopper to a plan", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscriptionDto>> HandleAsync(
        [FromBody] SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        var shopper = await users.GetUserAsync(User);
        if (shopper is null)
        {
            return Unauthorized();
        }

        // Complete or reconcile a dispatched write even if the shopper closes the connection.
        cancellationToken.ThrowIfCancellationRequested();
        using var budget = new CancellationTokenSource(SubscriptionRequestBudget.Limit);
        var result = await billing.SubscribeAsync(shopper, request.PlanHandle, budget.Token);
        return result.Created ? StatusCode(StatusCodes.Status201Created, result.Subscription) : Ok(result.Subscription);
    }
}

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[TypeFilter(typeof(SubscriptionErrorFilter))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MySubscriptionsEndpoint(SubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithoutRequest
    .WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "Lists the signed-in shopper's subscriptions", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<MySubscriptionsResponse>> HandleAsync(
        CancellationToken cancellationToken = default)
    {
        var shopper = await users.GetUserAsync(User);
        if (shopper is null)
        {
            return Unauthorized();
        }

        using var budget = SubscriptionRequestBudget.ForRead(cancellationToken);
        var subscriptions = await billing.ListSubscriptionsAsync(shopper.Id, budget.Token);
        return Ok(new MySubscriptionsResponse(subscriptions));
    }
}

internal static class SubscriptionRequestBudget
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    public static CancellationTokenSource ForRead(CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(Limit);
        return source;
    }
}

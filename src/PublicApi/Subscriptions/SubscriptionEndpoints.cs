using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionEndpoints
{
    internal const string AuthorizationPolicy = "SubscriptionBilling";
    internal const string BearerScheme = "PublicApiBearer";
}

[Authorize(Policy = SubscriptionEndpoints.AuthorizationPolicy)]
public sealed class SubscriptionPlanListEndpoint(SubscriptionBilling billing)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<SubscriptionPlanList>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", OperationId = "subscriptions.plans", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<SubscriptionPlanList>> HandleAsync(CancellationToken cancellationToken = default) =>
        Ok(await billing.ListPlansAsync(cancellationToken));
}

[Authorize(Policy = SubscriptionEndpoints.AuthorizationPolicy)]
public sealed class SubscribeEndpoint(SubscriptionBilling billing, UserManager<ApplicationUser> users)
    : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<ShopperSubscription>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribe to a plan", OperationId = "subscriptions.create", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public override async Task<ActionResult<ShopperSubscription>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                detail: "An email address on your account is required to subscribe.");
        }

        var (subscription, created) = await billing.SubscribeAsync(user, request, cancellationToken);
        if (subscription is null)
        {
            return Problem(statusCode: StatusCodes.Status404NotFound, detail: "That subscription plan is unavailable.");
        }

        if (subscription.State == "pending")
        {
            return Accepted(subscription);
        }

        return created ? StatusCode(StatusCodes.Status201Created, subscription) : Ok(subscription);
    }
}

[Authorize(Policy = SubscriptionEndpoints.AuthorizationPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MySubscriptionListEndpoint(SubscriptionBilling billing, UserManager<ApplicationUser> users)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<ShopperSubscriptionList>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List subscriptions for the signed-in shopper", OperationId = "subscriptions.mine", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<ShopperSubscriptionList>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        return user is null ? Unauthorized() : Ok(await billing.ListSubscriptionsAsync(user, cancellationToken));
    }
}

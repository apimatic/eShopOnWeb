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

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ListSubscriptionPlansEndpoint(ISubscriptionService subscriptions) : EndpointBaseAsync.WithoutRequest.WithActionResult<IReadOnlyList<SubscriptionPlan>>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List subscription plans", OperationId = "subscriptions.listPlans", Tags = new[] { "Subscriptions" })]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public override async Task<ActionResult<IReadOnlyList<SubscriptionPlan>>> HandleAsync(CancellationToken cancellationToken = default)
        => Ok(await subscriptions.ListPlansAsync(cancellationToken));
}

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class CreateSubscriptionEndpoint(UserManager<ApplicationUser> users, ISubscriptionService subscriptions) : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<ShopperSubscription>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribe the authenticated shopper to a plan", OperationId = "subscriptions.subscribe", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status200OK)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public override async Task<ActionResult<ShopperSubscription>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null) return Unauthorized();
        var (subscription, created) = await subscriptions.SubscribeAsync(user, request.PlanHandle, cancellationToken);
        return created ? StatusCode(StatusCodes.Status201Created, subscription) : Ok(subscription);
    }
}

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ListMySubscriptionsEndpoint(UserManager<ApplicationUser> users, ISubscriptionService subscriptions) : EndpointBaseAsync.WithoutRequest.WithActionResult<IReadOnlyList<ShopperSubscription>>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List the authenticated shopper's subscriptions", OperationId = "subscriptions.listMine", Tags = new[] { "Subscriptions" })]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public override async Task<ActionResult<IReadOnlyList<ShopperSubscription>>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null) return Unauthorized();
        return Ok(await subscriptions.ListMySubscriptionsAsync(user.Id, cancellationToken));
    }
}

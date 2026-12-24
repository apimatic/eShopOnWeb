using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeRequest : BaseRequest
{
    [Required, StringLength(255)]
    public string ProductHandle { get; set; } = string.Empty;
}

public sealed class PlansResponse(IReadOnlyList<SubscriptionPlan> plans) : BaseResponse
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; } = plans;
}

public sealed class MySubscriptionsResponse(IReadOnlyList<ShopperSubscription> subscriptions) : BaseResponse
{
    public IReadOnlyList<ShopperSubscription> Subscriptions { get; } = subscriptions;
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ListSubscriptionPlansEndpoint(ISubscriptionBilling billing) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<PlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available card-free plans", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<PlansResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        new PlansResponse(await billing.ListPlansAsync(cancellationToken));
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscribeEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<Enrollment>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Enroll in a plan or return the current enrollment", Tags = new[] { "SubscriptionEndpoints" })]
    [ProducesResponseType(typeof(Enrollment), 201)]
    [ProducesResponseType(typeof(Enrollment), 200)]
    public override async Task<ActionResult<Enrollment>> HandleAsync(SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        var shopper = await users.FindShopperAsync(User);
        if (shopper == null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(shopper.Email)) return UnprocessableEntity("An account email is required.");

        var result = await billing.SubscribeAsync(shopper.Id, shopper.Email, request.ProductHandle, cancellationToken);
        return result.Created ? Created("/api/my-subscriptions", result) : Ok(result);
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class MySubscriptionsEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "Read my subscriptions from Maxio", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var shopper = await users.FindShopperAsync(User);
        if (shopper == null) return Unauthorized();
        return new MySubscriptionsResponse(await billing.ListSubscriptionsAsync(shopper.Id, cancellationToken));
    }
}

internal static class ShopperIdentity
{
    public static Task<ApplicationUser?> FindShopperAsync(this UserManager<ApplicationUser> users, ClaimsPrincipal principal)
    {
        // Previously issued eShop tokens only carry the username. Never fall back for a stale user ID.
        if (users.GetUserId(principal) != null) return users.GetUserAsync(principal);
        return principal.Identity?.Name is string name ? users.FindByNameAsync(name) : Task.FromResult<ApplicationUser?>(null);
    }
}

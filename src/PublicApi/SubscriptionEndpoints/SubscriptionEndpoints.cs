using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json.Serialization;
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

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class SubscribeRequest : BaseRequest
{
    [Required, StringLength(255)]
    public string PlanHandle { get; set; } = "";
}

public class PlansResponse(IReadOnlyList<SubscriptionPlan> plans) : BaseResponse
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; } = plans;
}

public class SubscriptionsResponse(IReadOnlyList<SubscriptionDetails> subscriptions) : BaseResponse
{
    public IReadOnlyList<SubscriptionDetails> Subscriptions { get; } = subscriptions;
}

public class SubscribeResponse(SubscribeRequest request, SubscriptionDetails subscription) : BaseResponse(request.CorrelationId())
{
    public SubscriptionDetails Subscription { get; } = subscription;
}

internal static class ShopperIdentity
{
    public static Task<ApplicationUser?> GetShopperAsync(this UserManager<ApplicationUser> users, ClaimsPrincipal principal)
    {
        // Older eShop tokens contain only the username. Never fall back if an ID
        // was supplied but its account has since been removed.
        if (users.GetUserId(principal) != null) return users.GetUserAsync(principal);
        return principal.Identity?.Name is string name ? users.FindByNameAsync(name) : Task.FromResult<ApplicationUser?>(null);
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class ListPlansEndpoint(ISubscriptionService billing) : EndpointBaseAsync.WithoutRequest.WithActionResult<PlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available plans", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<PlansResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        new PlansResponse(await billing.GetPlansAsync(cancellationToken));
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscribeEndpoint(ISubscriptionService billing, UserManager<ApplicationUser> users)
    : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscribeResponse>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(SubscribeResponse), 201)]
    [ProducesResponseType(typeof(SubscribeResponse), 200)]
    [SwaggerOperation(Summary = "Enroll once per shopper and plan", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<SubscribeResponse>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetShopperAsync(User);
        if (user == null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email)) return UnprocessableEntity("An account email is required.");

        var result = await billing.SubscribeAsync(user.Id, user.Email, request.PlanHandle, cancellationToken);
        var response = new SubscribeResponse(request, result.Subscription);
        return result.Created ? Created("/api/my-subscriptions", response) : Ok(response);
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class MySubscriptionsEndpoint(ISubscriptionService billing, UserManager<ApplicationUser> users)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<SubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [SwaggerOperation(Summary = "List the current shopper's subscriptions", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<SubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = await users.GetShopperAsync(User);
        if (user == null) return Unauthorized();
        return new SubscriptionsResponse(await billing.GetSubscriptionsAsync(user.Id, cancellationToken));
    }
}

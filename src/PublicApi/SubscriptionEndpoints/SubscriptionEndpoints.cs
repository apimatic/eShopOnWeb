using System;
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
    [Required, MaxLength(255)]
    public string ProductHandle { get; set; } = string.Empty;
}

public sealed class ListPlansResponse(IReadOnlyList<SubscriptionPlan> plans) : BaseResponse
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; } = plans;
}

public sealed class SubscribeResponse(Guid correlationId, Subscription subscription) : BaseResponse(correlationId)
{
    public Subscription Subscription { get; } = subscription;
}

public sealed class MySubscriptionsResponse(IReadOnlyList<Subscription> subscriptions) : BaseResponse
{
    public IReadOnlyList<Subscription> Subscriptions { get; } = subscriptions;
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ListPlansEndpoint(ISubscriptionBilling billing) : EndpointBaseAsync.WithoutRequest.WithActionResult<ListPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<ListPlansResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        return new ListPlansResponse(await billing.ListPlansAsync(cancellationToken));
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscribeEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users)
    : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscribeResponse>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(SubscribeResponse), 201)]
    [ProducesResponseType(typeof(SubscribeResponse), 200)]
    [SwaggerOperation(Summary = "Enroll in a plan or return the existing subscription", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscribeResponse>> HandleAsync([FromBody] SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        var user = await users.FindShopperAsync(User);
        if (user == null || string.IsNullOrWhiteSpace(user.Email)) return Unauthorized();

        var result = await billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle, cancellationToken);
        var response = new SubscribeResponse(request.CorrelationId(), result.Subscription);
        return result.Created ? Created("/api/my-subscriptions", response) : Ok(response);
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class MySubscriptionsEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [ResponseCache(NoStore = true)]
    [SwaggerOperation(Summary = "List my current billing records", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = await users.FindShopperAsync(User);
        if (user == null) return Unauthorized();
        return new MySubscriptionsResponse(await billing.ListSubscriptionsAsync(user.Id, cancellationToken));
    }
}

internal static class ShopperIdentity
{
    internal static Task<ApplicationUser?> FindShopperAsync(this UserManager<ApplicationUser> users, ClaimsPrincipal principal)
    {
        if (users.GetUserId(principal) != null) return users.GetUserAsync(principal);
        // PublicApi tokens issued before NameIdentifier was added only have the name claim.
        return principal.Identity?.Name is string name ? users.FindByNameAsync(name) : Task.FromResult<ApplicationUser?>(null);
    }
}

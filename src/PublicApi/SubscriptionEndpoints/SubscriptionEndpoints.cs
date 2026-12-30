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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanDto(string Handle, string Name, string? Description,
    long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionDto(int Id, string? PlanHandle, string? PlanName,
    long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingAt);

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlanDto> Plans);

public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDto> Subscriptions);

public sealed class SubscribeRequest
{
    [Required, StringLength(200)]
    public string PlanHandle { get; init; } = string.Empty;
}

public sealed record SubscriptionPendingResponse(string Status);

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[TypeFilter(typeof(BillingExceptionFilter))]
public sealed class ListSubscriptionPlansEndpoint(SubscriptionBilling? billing = null)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<SubscriptionPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "Lists available subscription plans", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        return Ok(await (billing ?? throw BillingException.NotConfigured()).ListPlansAsync(cancellationToken));
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[TypeFilter(typeof(BillingExceptionFilter))]
public sealed class SubscribeEndpoint(UserManager<ApplicationUser> users, SubscriptionBilling? billing = null)
    : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDto>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribes the current shopper to a plan", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(SubscriptionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(SubscriptionDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(SubscriptionPendingResponse), StatusCodes.Status202Accepted)]
    public override async Task<ActionResult<SubscriptionDto>> HandleAsync(
        [FromBody] SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        var user = User.Identity?.Name is { } name ? await users.FindByNameAsync(name) : null;
        if (user is null)
        {
            return Unauthorized();
        }

        var (subscription, created) = await (billing ?? throw BillingException.NotConfigured())
            .SubscribeAsync(user, request.PlanHandle, cancellationToken);
        if (subscription is null)
        {
            Response.Headers.RetryAfter = "2";
            return Accepted("/api/my-subscriptions", new SubscriptionPendingResponse("pending"));
        }

        return created ? StatusCode(StatusCodes.Status201Created, subscription) : Ok(subscription);
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[TypeFilter(typeof(BillingExceptionFilter))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ListMySubscriptionsEndpoint(UserManager<ApplicationUser> users, SubscriptionBilling? billing = null)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "Lists the current shopper's subscriptions", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = User.Identity?.Name is { } name ? await users.FindByNameAsync(name) : null;
        if (user is null)
        {
            return Unauthorized();
        }

        return Ok(await (billing ?? throw BillingException.NotConfigured()).ListMineAsync(user.Id, cancellationToken));
    }
}

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.Logging;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents, string Currency, int Interval, string IntervalUnit);
public sealed record ShopperSubscription(int Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency,
    string State, DateTimeOffset? NextBillingDate);
public sealed record SubscribeRequest([Required, StringLength(255)] string PlanHandle);
public enum EnrollmentError { PlanNotFound, EmailRequired, Pending, Rejected }
public sealed record EnrollmentResult(ShopperSubscription? Subscription, bool Created = false, EnrollmentError? Error = null);

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ServiceFilter(typeof(BillingErrors))]
public sealed class SubscriptionPlansEndpoint(ISubscriptionBilling billing) : EndpointBaseAsync.WithoutRequest
    .WithActionResult<IReadOnlyList<SubscriptionPlan>>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<IReadOnlyList<SubscriptionPlan>>> HandleAsync(CancellationToken cancellationToken = default) =>
        Ok(await billing.ListPlansAsync(cancellationToken));
}

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ServiceFilter(typeof(BillingErrors))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscribeEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<ShopperSubscription>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribe the current shopper to a plan", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public override async Task<ActionResult<ShopperSubscription>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
            return Unauthorized();

        var result = await billing.SubscribeAsync(user, request.PlanHandle, cancellationToken);
        return result.Error switch
        {
            EnrollmentError.PlanNotFound => Problem(statusCode: 404, title: "The requested plan is not available."),
            EnrollmentError.EmailRequired => Problem(statusCode: 422, title: "An account email is required to subscribe."),
            EnrollmentError.Rejected => Problem(statusCode: 422, title: "The billing provider rejected the enrollment."),
            EnrollmentError.Pending => Problem(statusCode: 409, title: "Enrollment has not been confirmed yet.",
                detail: "Check your subscriptions or retry the same plan to look up the existing enrollment."),
            _ => result.Created ? StatusCode(StatusCodes.Status201Created, result.Subscription) : Ok(result.Subscription)
        };
    }
}

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ServiceFilter(typeof(BillingErrors))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MySubscriptionsEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<IReadOnlyList<ShopperSubscription>>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List the current shopper's subscriptions", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<IReadOnlyList<ShopperSubscription>>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
            return Unauthorized();
        return Ok(await billing.ListSubscriptionsAsync(user, cancellationToken));
    }
}

internal sealed class BillingErrors(ILogger<BillingErrors> logger) : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        switch (context.Exception)
        {
            case MaxioException ex:
                logger.LogWarning("Maxio billing operation {Operation} failed with HTTP status {Status}", ex.Operation, (int?)ex.Status);
                break;
            case DbException or DbUpdateException:
                logger.LogError("The billing identity or enrollment store is unavailable.");
                break;
            default:
                return;
        }

        context.Result = new ObjectResult(new ProblemDetails
        {
            Title = "Subscription billing is temporarily unavailable.",
            Status = StatusCodes.Status503ServiceUnavailable
        }) { StatusCode = StatusCodes.Status503ServiceUnavailable, ContentTypes = { "application/problem+json" } };
    }
}

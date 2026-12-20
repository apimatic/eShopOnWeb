using System;
using System.Collections.Generic;
using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public string? ProductFamilyHandle { get; set; }
}

public sealed class SubscriptionDto
{
    public long Id { get; set; }
    public string State { get; set; } = string.Empty;
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public int PriceInCents { get; set; }
    public decimal Price { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public string? Reference { get; set; }
}

public sealed class SubscriptionPlanListResponse : BaseResponse
{
    public SubscriptionPlanListResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionPlanDto> SubscriptionPlans { get; set; } = new();
}

public sealed class MySubscriptionListResponse : BaseResponse
{
    public MySubscriptionListResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

public sealed class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>True when this request created the subscription; false on an idempotent replay.</summary>
    public bool CreatedNow { get; set; }
}

internal static class SubscriptionPresentation
{
    public static SubscriptionPlanDto ToDto(MaxioPlan plan) => new()
    {
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Price = plan.PriceInCents / 100m,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        ProductFamilyHandle = plan.ProductFamilyHandle,
    };

    public static SubscriptionDto ToDto(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        PriceInCents = subscription.PriceInCents,
        Price = subscription.PriceInCents / 100m,
        // Maxio calls this next_assessment_at: the next renewal/billing date.
        NextBillingDate = subscription.NextBillingAt,
        CurrentPeriodEndsAt = subscription.PeriodEndsAt,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod,
        Reference = subscription.Reference,
    };

    public static (string UserId, string Email) IdentityFrom(HttpContext httpContext)
    {
        var user = httpContext.User;
        var userId = user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                     ?? user.FindFirst("sub")?.Value
                     ?? user.Identity?.Name;
        var email = user.FindFirst(ClaimTypes.Email)?.Value ?? user.Identity?.Name ?? string.Empty;

        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("The access token does not identify a user.");
        }

        return (userId, email);
    }

    public static (string UserId, string Email) IdentityFrom(CreateSubscriptionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.UserId))
        {
            throw new ArgumentException("The access token does not identify a user.");
        }

        return (request.UserId, request.Email ?? string.Empty);
    }

    public static IResult FromException(Exception exception) => exception switch
    {
        MaxioConfigurationException config => Results.Problem(
            title: "Subscription billing is not configured.",
            detail: config.Message,
            statusCode: StatusCodes.Status503ServiceUnavailable),
        MaxioApiException api => Results.Problem(
            title: "Maxio billing request failed.",
            detail: api.Errors.Count > 0 ? string.Join("; ", api.Errors) : api.Message,
            statusCode: StatusCodes.Status502BadGateway),
        ArgumentException argument => Results.BadRequest(new { error = argument.Message }),
        _ => Results.Problem(
            title: "Subscription request failed.",
            detail: exception.Message,
            statusCode: StatusCodes.Status500InternalServerError),
    };
}

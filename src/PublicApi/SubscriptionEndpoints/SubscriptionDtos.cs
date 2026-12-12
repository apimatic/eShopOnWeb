using System;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    public static SubscriptionPlanDto From(SubscriptionPlan plan) => new()
    {
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Price = plan.PriceInCents / 100m,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
    };
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string State { get; set; } = string.Empty;
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string? Currency { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    /// <summary>When the next regularly scheduled charge occurs (end of the current billing period).</summary>
    public DateTimeOffset? NextBillingAt { get; set; }
    /// <summary>When payment capture will next be attempted; differs from NextBillingAt after a failed renewal.</summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }

    public static SubscriptionDto From(SubscriptionSummary s) => new()
    {
        Id = s.Id,
        State = s.State,
        PlanHandle = s.PlanHandle,
        PlanName = s.PlanName,
        PriceInCents = s.PriceInCents,
        Price = s.PriceInCents / 100m,
        Currency = s.Currency,
        Interval = s.Interval,
        IntervalUnit = s.IntervalUnit,
        NextBillingAt = s.NextBillingAt,
        NextAssessmentAt = s.NextAssessmentAt,
        CurrentPeriodStartedAt = s.CurrentPeriodStartedAt,
        ActivatedAt = s.ActivatedAt,
        CreatedAt = s.CreatedAt,
    };
}

internal static class BillingResults
{
    /// <summary>Same error body shape as the app's ExceptionMiddleware; the message is caller-safe.</summary>
    public static IResult Error(int statusCode, string message) =>
        Results.Json(new BlazorShared.Models.ErrorDetails { StatusCode = statusCode, Message = message }, statusCode: statusCode);

    public static IResult From(BillingException ex) => Error(ex.HttpStatus, ex.Message);
}

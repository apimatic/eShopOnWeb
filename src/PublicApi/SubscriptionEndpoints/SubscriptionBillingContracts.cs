using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    long? PriceInCents,
    decimal? Price,
    int? BillingInterval,
    string? BillingIntervalUnit,
    bool? RequiresCreditCard);

public sealed record SubscriptionPlansResponse(
    IReadOnlyList<SubscriptionPlanDto> Plans,
    bool Truncated);

public sealed class SubscribeRequest
{
    [Required]
    [StringLength(255, MinimumLength = 1)]
    public string PlanHandle { get; init; } = string.Empty;

    [StringLength(100)]
    public string? FirstName { get; init; }

    [StringLength(100)]
    public string? LastName { get; init; }
}

public sealed record SubscriptionDto(
    int? Id,
    string? PlanHandle,
    string PlanName,
    long? PriceInCents,
    decimal? Price,
    string? Currency,
    string? State,
    DateTimeOffset? NextBillingAt);

public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDto> Subscriptions);

public sealed record BillingProblem(int StatusCode, string Title, bool OutcomeUnknown = false);

public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(BillingProblem problem)
        : base(problem.Title)
    {
        Problem = problem;
    }

    public BillingProblem Problem { get; }
}

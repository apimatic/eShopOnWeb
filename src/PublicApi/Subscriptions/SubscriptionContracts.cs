using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscribeRequest
{
    public string PlanHandle { get; init; } = string.Empty;
    public string FirstName { get; init; } = string.Empty;
    public string LastName { get; init; } = string.Empty;
}

public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    decimal Price,
    string Currency,
    int? Interval,
    string? IntervalUnit);

public sealed class SubscriptionPlansResponse
{
    public IReadOnlyList<SubscriptionPlanDto> Plans { get; init; } = Array.Empty<SubscriptionPlanDto>();
    public bool IsTruncated { get; init; }
}

public sealed record SubscriptionSummaryDto(
    int? Id,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    string? Currency,
    string State,
    DateTimeOffset? NextBillingDate,
    int? BillingInterval,
    string? BillingIntervalUnit);

public sealed class SubscriptionOperationResponse
{
    public bool IsPending { get; init; }
    public SubscriptionSummaryDto Subscription { get; init; } = null!;
}

public sealed class MySubscriptionsResponse
{
    public IReadOnlyList<SubscriptionSummaryDto> Subscriptions { get; init; } = Array.Empty<SubscriptionSummaryDto>();
}

public enum MaxioBillingFailureKind
{
    ApiResponse,
    UnreadableResponse,
    Connection,
    Authentication,
    Deadline,
    Configuration
}

public sealed class MaxioBillingException : Exception
{
    public MaxioBillingException(int httpStatusCode, string message, MaxioBillingFailureKind kind, int? providerStatusCode = null)
        : base(message)
    {
        HttpStatusCode = httpStatusCode;
        Kind = kind;
        ProviderStatusCode = providerStatusCode;
    }

    public int HttpStatusCode { get; }
    public MaxioBillingFailureKind Kind { get; }
    public int? ProviderStatusCode { get; }
}
